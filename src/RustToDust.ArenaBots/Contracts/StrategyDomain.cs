using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Contracts
{
    public static class BrainArchitectureId
    {
        public const string Utility = "utility";
        public const string Goap = "goap";
        public const string BehaviorTree = "behavior_tree";
        public const string Legacy = "legacy";
        public const string Calibration = "calibration";
    }

    public static class BotStrategyId
    {
        public const string KiteSniper = "kite_sniper";
        public const string ThermalBrawler = "thermal_brawler";
        public const string SalvageScavenger = "salvage_scavenger";
        public const string FlankAmbush = "flank_ambush";
        public const string ZoneController = "zone_controller";
    }

    public sealed record StrategyDefinition(
        string StrategyId,
        string DisplayName,
        string DoctrineSummary);

    public static class StrategyCatalog
    {
        public static readonly IReadOnlyList<StrategyDefinition> All = new StrategyDefinition[]
        {
            new(BotStrategyId.KiteSniper, "Kite Sniper", "Hold long-range firing lanes, preserve thermal headroom, break contact under pressure."),
            new(BotStrategyId.ThermalBrawler, "Thermal Brawler", "Ride the Aetheria thermal plateau at medium-close range and push damaged targets."),
            new(BotStrategyId.SalvageScavenger, "Salvage Scavenger", "Prioritize high-tier chassis and module upgrades early before committing to duels."),
            new(BotStrategyId.FlankAmbush, "Flank Ambush", "Exploit enemy yaw facing to approach rear/side hemispheres and peek from cover."),
            new(BotStrategyId.ZoneController, "Zone Controller", "Anchor safe-ring interior, contest center drops, and punish ring-edge stragglers.")
        };

        private static readonly HashSet<string> KnownIds = new(StringComparer.Ordinal)
        {
            BotStrategyId.KiteSniper,
            BotStrategyId.ThermalBrawler,
            BotStrategyId.SalvageScavenger,
            BotStrategyId.FlankAmbush,
            BotStrategyId.ZoneController
        };

        public static bool IsKnown(string? strategyId) =>
            !string.IsNullOrWhiteSpace(strategyId) && KnownIds.Contains(strategyId);
    }

    public interface IBotStrategyConfig
    {
        string ArchitectureId { get; }
        string StrategyId { get; }
        void Validate();
    }

    public sealed class IncompatibleStrategyException : InvalidOperationException
    {
        public IncompatibleStrategyException(string architectureId, string strategyId, string? reason = null)
            : base(string.IsNullOrWhiteSpace(reason)
                ? $"Strategy '{strategyId}' is incompatible with brain architecture '{architectureId}'."
                : $"Strategy '{strategyId}' is incompatible with brain architecture '{architectureId}': {reason}")
        {
            ArchitectureId = architectureId;
            StrategyId = strategyId;
        }

        public string ArchitectureId { get; }
        public string StrategyId { get; }
    }

    public sealed class BrainArchitectureDescriptor
    {
        private readonly HashSet<string> _supportedStrategies;
        private readonly Func<string, IBotStrategyConfig> _parseConfig;
        private readonly Func<string, IBotStrategyConfig, IBotBrain> _createBrain;

        public BrainArchitectureDescriptor(
            string architectureId,
            string displayName,
            Type brainType,
            Type configType,
            IReadOnlyList<string> supportedStrategies,
            Func<string, IBotStrategyConfig> parseConfig,
            Func<string, IBotStrategyConfig, IBotBrain> createBrain)
        {
            ArchitectureId = architectureId;
            DisplayName = displayName;
            BrainType = brainType;
            ConfigType = configType;
            SupportedStrategies = supportedStrategies;
            _supportedStrategies = new HashSet<string>(supportedStrategies, StringComparer.Ordinal);
            _parseConfig = parseConfig;
            _createBrain = createBrain;
        }

        public string ArchitectureId { get; }
        public string DisplayName { get; }
        public Type BrainType { get; }
        public Type ConfigType { get; }
        public IReadOnlyList<string> SupportedStrategies { get; }

        public bool SupportsStrategy(string strategyId) =>
            !string.IsNullOrWhiteSpace(strategyId) && _supportedStrategies.Contains(strategyId);

        public void EnsureCompatible(string strategyId)
        {
            if (!SupportsStrategy(strategyId))
            {
                throw new IncompatibleStrategyException(
                    ArchitectureId,
                    strategyId,
                    $"Supported strategies: [{string.Join(", ", SupportedStrategies)}].");
            }
        }

        public IBotStrategyConfig ParseAndValidateConfig(string strategyId, string configJson)
        {
            EnsureCompatible(strategyId);
            if (string.IsNullOrWhiteSpace(configJson))
            {
                throw new ArgumentException("Strategy config JSON cannot be empty.", nameof(configJson));
            }

            IBotStrategyConfig config = _parseConfig(configJson);
            if (!string.Equals(config.ArchitectureId, ArchitectureId, StringComparison.Ordinal))
            {
                throw new IncompatibleStrategyException(
                    ArchitectureId,
                    strategyId,
                    $"Parsed config belonged to architecture '{config.ArchitectureId}'.");
            }
            if (!string.Equals(config.StrategyId, strategyId, StringComparison.Ordinal))
            {
                throw new IncompatibleStrategyException(
                    ArchitectureId,
                    strategyId,
                    $"Config JSON declared strategyId '{config.StrategyId}' instead of '{strategyId}'.");
            }

            config.Validate();
            return config;
        }

        public IBotBrain CreateBrain(string botId, IBotStrategyConfig config)
        {
            if (!BotRegistry.IsValidBotId(botId))
            {
                throw new ArgumentException($"Invalid botId '{botId}'. Must match ^[a-z0-9_]+$.", nameof(botId));
            }
            ArgumentNullException.ThrowIfNull(config);
            if (!string.Equals(config.ArchitectureId, ArchitectureId, StringComparison.Ordinal))
            {
                throw new IncompatibleStrategyException(
                    ArchitectureId,
                    config.StrategyId,
                    $"Config architecture '{config.ArchitectureId}' does not match '{ArchitectureId}'.");
            }
            EnsureCompatible(config.StrategyId);
            config.Validate();
            return _createBrain(botId, config);
        }
    }

    public static class BrainArchitectureRegistry
    {
        public static readonly JsonSerializerOptions StrictConfigJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
            WriteIndented = true
        };

        private static readonly Dictionary<string, BrainArchitectureDescriptor> Descriptors = BuildDescriptors();

        public static IReadOnlyCollection<BrainArchitectureDescriptor> All => Descriptors.Values;

        public static bool TryGet(string architectureId, out BrainArchitectureDescriptor descriptor)
        {
            if (string.IsNullOrWhiteSpace(architectureId))
            {
                descriptor = null!;
                return false;
            }
            return Descriptors.TryGetValue(architectureId, out descriptor!);
        }

        public static BrainArchitectureDescriptor GetRequired(string architectureId)
        {
            if (!TryGet(architectureId, out var descriptor))
            {
                throw new KeyNotFoundException(
                    $"Unknown brain architecture '{architectureId}'. Available: {string.Join(", ", Descriptors.Keys)}.");
            }
            return descriptor;
        }

        public static bool IsCompatible(string architectureId, string strategyId) =>
            TryGet(architectureId, out var desc) && desc.SupportsStrategy(strategyId);

        public static IBotStrategyConfig ParseConfig(string architectureId, string strategyId, string configJson)
        {
            var desc = GetRequired(architectureId);
            return desc.ParseAndValidateConfig(strategyId, configJson);
        }

        public static string SerializeConfig(IBotStrategyConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            config.Validate();
            return JsonSerializer.Serialize(config, config.GetType(), StrictConfigJsonOptions);
        }

        public static IBotBrain CreateConfiguredBrain(string botId, string architectureId, string strategyId, string configJson)
        {
            var desc = GetRequired(architectureId);
            var cfg = desc.ParseAndValidateConfig(strategyId, configJson);
            return desc.CreateBrain(botId, cfg);
        }

        public static IBotBrain CreateConfiguredBrain(string botId, IBotStrategyConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            var desc = GetRequired(config.ArchitectureId);
            return desc.CreateBrain(botId, config);
        }

        public static IBotBrain CreateConfiguredBrain(string botId, IBotStrategyConfig config, ContenderTuning? tuning)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (tuning is null || tuning.Value.IsNeutral)
            {
                return CreateConfiguredBrain(botId, config);
            }

            var desc = GetRequired(config.ArchitectureId);
            desc.EnsureCompatible(config.StrategyId);
            config.Validate();

            return config switch
            {
                UtilityStrategyConfig u => new UtilityBrain(botId, u, tuning),
                GoapStrategyConfig g => new GoapBrain(botId, g, tuning),
                BehaviorTreeStrategyConfig b => new BehaviorTreeBrain(botId, b, tuning),
                _ => desc.CreateBrain(botId, config)
            };
        }

        private static Dictionary<string, BrainArchitectureDescriptor> BuildDescriptors()
        {
            var map = new Dictionary<string, BrainArchitectureDescriptor>(StringComparer.Ordinal);

            map[BrainArchitectureId.Utility] = new BrainArchitectureDescriptor(
                architectureId: BrainArchitectureId.Utility,
                displayName: "Multi-Consideration Utility AI",
                brainType: typeof(UtilityBrain),
                configType: typeof(UtilityStrategyConfig),
                supportedStrategies: new[]
                {
                    BotStrategyId.KiteSniper,
                    BotStrategyId.ThermalBrawler,
                    BotStrategyId.ZoneController,
                    BotStrategyId.SalvageScavenger
                },
                parseConfig: static json =>
                {
                    var cfg = JsonSerializer.Deserialize<UtilityStrategyConfig>(json, StrictConfigJsonOptions)
                        ?? throw new ArgumentException("UtilityStrategyConfig JSON deserialized to null.");
                    return cfg;
                },
                createBrain: static (botId, cfg) => new UtilityBrain(botId, (UtilityStrategyConfig)cfg));

            map[BrainArchitectureId.Goap] = new BrainArchitectureDescriptor(
                architectureId: BrainArchitectureId.Goap,
                displayName: "Symbolic A* GOAP Planner",
                brainType: typeof(GoapBrain),
                configType: typeof(GoapStrategyConfig),
                supportedStrategies: new[]
                {
                    BotStrategyId.SalvageScavenger,
                    BotStrategyId.FlankAmbush,
                    BotStrategyId.ThermalBrawler,
                    BotStrategyId.ZoneController
                },
                parseConfig: static json =>
                {
                    var cfg = JsonSerializer.Deserialize<GoapStrategyConfig>(json, StrictConfigJsonOptions)
                        ?? throw new ArgumentException("GoapStrategyConfig JSON deserialized to null.");
                    return cfg;
                },
                createBrain: static (botId, cfg) => new GoapBrain(botId, (GoapStrategyConfig)cfg));

            map[BrainArchitectureId.BehaviorTree] = new BrainArchitectureDescriptor(
                architectureId: BrainArchitectureId.BehaviorTree,
                displayName: "Compositional Behavior Tree",
                brainType: typeof(BehaviorTreeBrain),
                configType: typeof(BehaviorTreeStrategyConfig),
                supportedStrategies: new[]
                {
                    BotStrategyId.KiteSniper,
                    BotStrategyId.FlankAmbush,
                    BotStrategyId.ZoneController
                },
                parseConfig: static json =>
                {
                    var cfg = JsonSerializer.Deserialize<BehaviorTreeStrategyConfig>(json, StrictConfigJsonOptions)
                        ?? throw new ArgumentException("BehaviorTreeStrategyConfig JSON deserialized to null.");
                    return cfg;
                },
                createBrain: static (botId, cfg) => new BehaviorTreeBrain(botId, (BehaviorTreeStrategyConfig)cfg));

            return map;
        }
    }
}
