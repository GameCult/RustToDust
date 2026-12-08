using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBench.Evolution
{
    public sealed record PresetExportResult(
        string OutputPath,
        int SlotCount,
        IReadOnlyList<(string SlotKey, string BotId, double Elo, double ConservativeScore)> ExportedSlots);

    public static class PresetExporter
    {
        public static string? TryFindDefaultPromotedPresetsPath()
        {
            string?[] roots = { Environment.CurrentDirectory, AppContext.BaseDirectory };
            foreach (string? start in roots)
            {
                if (string.IsNullOrWhiteSpace(start))
                {
                    continue;
                }
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    string candidate = Path.Combine(dir.FullName, "src", "RustToDust.ArenaBots", "Contracts", "PromotedPresets.cs");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                    dir = dir.Parent;
                }
            }
            return null;
        }

        public static PresetExportResult Export(string leagueDir, string outCsPath)
        {
            if (string.IsNullOrWhiteSpace(leagueDir))
            {
                throw new ArgumentException("League directory is required.", nameof(leagueDir));
            }
            if (string.IsNullOrWhiteSpace(outCsPath))
            {
                throw new ArgumentException("Output C# path is required.", nameof(outCsPath));
            }

            var store = new LeagueStore(leagueDir);
            var roster = store.LoadRoster();
            var slotKeys = new List<string>(roster.Champions.Keys);
            slotKeys.Sort(StringComparer.Ordinal);

            if (slotKeys.Count == 0)
            {
                throw new InvalidOperationException($"League roster at '{store.ChampionsPath}' contains zero champion slots.");
            }

            var parsed = new List<(ChampionSlot Slot, IBotStrategyConfig Config)>(slotKeys.Count);
            var exportedSummary = new List<(string SlotKey, string BotId, double Elo, double ConservativeScore)>(slotKeys.Count);

            for (int i = 0; i < slotKeys.Count; i++)
            {
                var slot = roster.Champions[slotKeys[i]];
                var cfg = BrainArchitectureRegistry.ParseConfig(slot.ArchitectureId, slot.StrategyId, slot.ConfigJson);
                parsed.Add((slot, cfg));
                exportedSummary.Add((slot.SlotKey, slot.BotId, slot.Elo, slot.ConservativeScore));
            }

            string code = GeneratePromotedPresetsSource(parsed);
            string fullOut = Path.GetFullPath(outCsPath);
            LeagueStore.WriteTextAtomic(fullOut, code);

            return new PresetExportResult(fullOut, parsed.Count, exportedSummary);
        }

        public static string GeneratePromotedPresetsSource(IReadOnlyList<(ChampionSlot Slot, IBotStrategyConfig Config)> slots)
        {
            ArgumentNullException.ThrowIfNull(slots);
            var sb = new StringBuilder(8192);
            sb.Append("using System;\n");
            sb.Append("using System.Collections.Generic;\n");
            sb.Append("using RustToDust.ArenaBots.Brains.BehaviorTree;\n");
            sb.Append("using RustToDust.ArenaBots.Brains.Goap;\n");
            sb.Append("using RustToDust.ArenaBots.Brains.Utility;\n\n");
            sb.Append("namespace RustToDust.ArenaBots.Contracts\n{\n");
            sb.Append("    public sealed record PromotedPresetSpec(\n");
            sb.Append("        string SlotKey,\n");
            sb.Append("        string ChampionBotId,\n");
            sb.Append("        string ArchitectureId,\n");
            sb.Append("        string StrategyId,\n");
            sb.Append("        double Elo,\n");
            sb.Append("        double ConservativeScore,\n");
            sb.Append("        string PromotedUtc,\n");
            sb.Append("        IBotStrategyConfig Config);\n\n");
            sb.Append("    public static class PromotedPresets\n    {\n");
            sb.Append("        public static readonly IReadOnlyList<PromotedPresetSpec> All = BuildAll();\n\n");
            sb.Append("        public static bool TryGetBySlotKey(string slotKey, out PromotedPresetSpec spec)\n        {\n");
            sb.Append("            if (!string.IsNullOrWhiteSpace(slotKey))\n            {\n");
            sb.Append("                for (int i = 0; i < All.Count; i++)\n                {\n");
            sb.Append("                    if (string.Equals(All[i].SlotKey, slotKey, StringComparison.Ordinal))\n                    {\n");
            sb.Append("                        spec = All[i];\n");
            sb.Append("                        return true;\n");
            sb.Append("                    }\n                }\n            }\n");
            sb.Append("            spec = null!;\n");
            sb.Append("            return false;\n        }\n\n");
            sb.Append("        public static bool TryGetByChampionBotId(string botId, out PromotedPresetSpec spec)\n        {\n");
            sb.Append("            if (!string.IsNullOrWhiteSpace(botId))\n            {\n");
            sb.Append("                for (int i = 0; i < All.Count; i++)\n                {\n");
            sb.Append("                    if (string.Equals(All[i].ChampionBotId, botId, StringComparison.Ordinal))\n                    {\n");
            sb.Append("                        spec = All[i];\n");
            sb.Append("                        return true;\n");
            sb.Append("                    }\n                }\n            }\n");
            sb.Append("            spec = null!;\n");
            sb.Append("            return false;\n        }\n\n");
            sb.Append("        private static IReadOnlyList<PromotedPresetSpec> BuildAll()\n        {\n");
            sb.Append("            var presets = new PromotedPresetSpec[]\n            {\n");

            for (int i = 0; i < slots.Count; i++)
            {
                var (slot, cfg) = slots[i];
                sb.Append("                new(\n");
                sb.Append($"                    SlotKey: \"{Escape(slot.SlotKey)}\",\n");
                sb.Append($"                    ChampionBotId: \"{Escape(slot.BotId)}\",\n");
                sb.Append($"                    ArchitectureId: {ArchExpr(slot.ArchitectureId)},\n");
                sb.Append($"                    StrategyId: {StratExpr(slot.StrategyId)},\n");
                sb.Append(string.Format(CultureInfo.InvariantCulture, "                    Elo: {0:0.0###},\n", slot.Elo));
                sb.Append(string.Format(CultureInfo.InvariantCulture, "                    ConservativeScore: {0:0.0###},\n", slot.ConservativeScore));
                sb.Append($"                    PromotedUtc: \"{Escape(slot.PromotedUtc)}\",\n");
                sb.Append("                    Config: ");
                AppendConfigInitializer(sb, cfg);
                sb.Append(")");
                sb.Append(i + 1 < slots.Count ? ",\n" : "\n");
            }

            sb.Append("            };\n\n");
            sb.Append("            for (int i = 0; i < presets.Length; i++)\n            {\n");
            sb.Append("                presets[i].Config.Validate();\n");
            sb.Append("            }\n\n");
            sb.Append("            return presets;\n        }\n    }\n}\n");
            return sb.ToString();
        }

        private static void AppendConfigInitializer(StringBuilder sb, IBotStrategyConfig config)
        {
            switch (config)
            {
                case UtilityStrategyConfig u:
                    sb.Append("new UtilityStrategyConfig\n                    {\n");
                    sb.Append($"                        StrategyId = {StratExpr(u.StrategyId)},\n");
                    sb.Append($"                        PreferredRangeRatio = {FmtF(u.PreferredRangeRatio)},\n");
                    sb.Append($"                        ThermalHoldRatio = {FmtF(u.ThermalHoldRatio)},\n");
                    sb.Append($"                        ThermalResumeRatio = {FmtF(u.ThermalResumeRatio)},\n");
                    sb.Append($"                        ScavengeDesire = {FmtF(u.ScavengeDesire)},\n");
                    sb.Append($"                        ChassisUpgradeWeight = {FmtF(u.ChassisUpgradeWeight)},\n");
                    sb.Append($"                        OrdnanceDodgeWeight = {FmtF(u.OrdnanceDodgeWeight)},\n");
                    sb.Append($"                        RingPanicBufferM = {FmtF(u.RingPanicBufferM)},\n");
                    sb.Append($"                        FocusFireBonus = {FmtF(u.FocusFireBonus)},\n");
                    sb.Append($"                        ActionHysteresis = {FmtF(u.ActionHysteresis)},\n");
                    sb.Append($"                        AggressivePushHpRatio = {FmtF(u.AggressivePushHpRatio)}\n");
                    sb.Append("                    }");
                    break;

                case GoapStrategyConfig g:
                    sb.Append("new GoapStrategyConfig\n                    {\n");
                    sb.Append($"                        StrategyId = {StratExpr(g.StrategyId)},\n");
                    sb.Append($"                        ReplanIntervalSec = {FmtF(g.ReplanIntervalSec)},\n");
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "                        PlanHorizon = {0},\n", g.PlanHorizon));
                    sb.Append($"                        ThermalVentThreshold = {FmtF(g.ThermalVentThreshold)},\n");
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "                        MinUpgradeChassisScore = {0},\n", g.MinUpgradeChassisScore));
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "                        TargetUpgradeCount = {0},\n", g.TargetUpgradeCount));
                    sb.Append($"                        FlankAngleBias = {FmtF(g.FlankAngleBias)},\n");
                    sb.Append($"                        RingMarginM = {FmtF(g.RingMarginM)},\n");
                    sb.Append($"                        ActionCostRingEscape = {FmtF(g.ActionCostRingEscape)},\n");
                    sb.Append($"                        ActionCostScavenge = {FmtF(g.ActionCostScavenge)},\n");
                    sb.Append($"                        ActionCostFlank = {FmtF(g.ActionCostFlank)},\n");
                    sb.Append($"                        ActionCostVentInCover = {FmtF(g.ActionCostVentInCover)},\n");
                    sb.Append($"                        ActionCostAssault = {FmtF(g.ActionCostAssault)},\n");
                    sb.Append($"                        PreferRangeRatio = {FmtF(g.PreferRangeRatio)}\n");
                    sb.Append("                    }");
                    break;

                case BehaviorTreeStrategyConfig b:
                    sb.Append("new BehaviorTreeStrategyConfig\n                    {\n");
                    sb.Append($"                        StrategyId = {StratExpr(b.StrategyId)},\n");
                    sb.Append($"                        RingEscapeMarginM = {FmtF(b.RingEscapeMarginM)},\n");
                    sb.Append($"                        DodgeThreatRadiusM = {FmtF(b.DodgeThreatRadiusM)},\n");
                    sb.Append($"                        ThermalPauseRatio = {FmtF(b.ThermalPauseRatio)},\n");
                    sb.Append($"                        ThermalResumeRatio = {FmtF(b.ThermalResumeRatio)},\n");
                    sb.Append($"                        CoverBreakHpRatio = {FmtF(b.CoverBreakHpRatio)},\n");
                    sb.Append($"                        FlankCosThreshold = {FmtF(b.FlankCosThreshold)},\n");
                    sb.Append($"                        EngageRangeRatio = {FmtF(b.EngageRangeRatio)},\n");
                    sb.Append($"                        PeekCommitSec = {FmtF(b.PeekCommitSec)},\n");
                    sb.Append($"                        PatrolSweepRadiusRatio = {FmtF(b.PatrolSweepRadiusRatio)},\n");
                    sb.Append($"                        RequireLosForFlankPeek = {(b.RequireLosForFlankPeek ? "true" : "false")}\n");
                    sb.Append("                    }");
                    break;

                default:
                    throw new ArgumentException($"Unsupported config type '{config.GetType().Name}'.", nameof(config));
            }
        }

        private static string FmtF(float v)
        {
            // "G" (Ryu shortest round-trip in .NET 8) guarantees bit-exact float parse fidelity without truncation
            string s = v.ToString("G", CultureInfo.InvariantCulture);
            if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e'))
            {
                s += ".0";
            }
            return s + "f";
        }

        private static string ArchExpr(string archId) => archId switch
        {
            BrainArchitectureId.Utility => "BrainArchitectureId.Utility",
            BrainArchitectureId.Goap => "BrainArchitectureId.Goap",
            BrainArchitectureId.BehaviorTree => "BrainArchitectureId.BehaviorTree",
            _ => $"\"{Escape(archId)}\""
        };

        private static string StratExpr(string stratId) => stratId switch
        {
            BotStrategyId.KiteSniper => "BotStrategyId.KiteSniper",
            BotStrategyId.ThermalBrawler => "BotStrategyId.ThermalBrawler",
            BotStrategyId.SalvageScavenger => "BotStrategyId.SalvageScavenger",
            BotStrategyId.FlankAmbush => "BotStrategyId.FlankAmbush",
            BotStrategyId.ZoneController => "BotStrategyId.ZoneController",
            _ => $"\"{Escape(stratId)}\""
        };

        private static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }
}
