using System;
using System.Collections.Generic;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots
{
    public sealed record BotRegistryEntry(
        string Id,
        bool IsCalibration,
        Type BrainType,
        Func<IBotBrain> Create,
        string ArchitectureId = "legacy",
        string StrategyId = "custom",
        bool IsFrozenAnchor = false);

    public static class BotRegistry
    {
        public const string BaselineBotId = "v0_baseline";

        private static readonly Lazy<IReadOnlyList<BotRegistryEntry>> CachedEntries = new(DiscoverAll);

        public static IReadOnlyList<BotRegistryEntry> AllEntries => CachedEntries.Value;

        public static IReadOnlyList<BotRegistryEntry> CompetitiveEntries
        {
            get
            {
                var list = new List<BotRegistryEntry>();
                foreach (var entry in AllEntries)
                {
                    if (!entry.IsCalibration)
                    {
                        list.Add(entry);
                    }
                }
                return list;
            }
        }

        public static IReadOnlyList<BotRegistryEntry> FrozenAnchorEntries
        {
            get
            {
                var list = new List<BotRegistryEntry>();
                foreach (var entry in AllEntries)
                {
                    if (!entry.IsCalibration && (entry.IsFrozenAnchor || string.Equals(entry.Id, BaselineBotId, StringComparison.Ordinal)))
                    {
                        list.Add(entry);
                    }
                }
                return list;
            }
        }

        public static bool TryGetEntry(string id, out BotRegistryEntry entry)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                foreach (var item in AllEntries)
                {
                    if (string.Equals(item.Id, id, StringComparison.Ordinal))
                    {
                        entry = item;
                        return true;
                    }
                }

                const string livePrefix = "live__";
                if (id.StartsWith(livePrefix, StringComparison.Ordinal) &&
                    PromotedPresets.TryGetBySlotKey(id[livePrefix.Length..], out var promoted))
                {
                    var desc = BrainArchitectureRegistry.GetRequired(promoted.ArchitectureId);
                    string capturedId = id;
                    entry = new BotRegistryEntry(
                        Id: capturedId,
                        IsCalibration: false,
                        BrainType: desc.BrainType,
                        Create: () => BrainArchitectureRegistry.CreateConfiguredBrain(capturedId, promoted.Config),
                        ArchitectureId: promoted.ArchitectureId,
                        StrategyId: promoted.StrategyId,
                        IsFrozenAnchor: false);
                    return true;
                }
            }
            entry = null!;
            return false;
        }

        public static bool TryResolve(string id, out Func<IBotBrain> factory)
        {
            if (TryGetEntry(id, out var entry))
            {
                factory = entry.Create;
                return true;
            }
            factory = null!;
            return false;
        }

        public static IBotBrain Create(string id)
        {
            if (!TryResolve(id, out var factory))
            {
                throw new KeyNotFoundException($"Unknown bot id '{id}'. Available bots: {FormatAvailableIds()}.");
            }
            return factory();
        }

        public static IReadOnlyList<BotRegistryEntry> ResolveSelection(
            string? botsArg,
            bool includeCalibration = false,
            bool includeBaseline = true)
        {
            if (botsArg is not null && string.IsNullOrWhiteSpace(botsArg))
            {
                throw new ArgumentException("Bot selection cannot be empty.", nameof(botsArg));
            }

            if (botsArg is null ||
                string.Equals(botsArg.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                var selected = new List<BotRegistryEntry>();
                foreach (var entry in AllEntries)
                {
                    if (!includeCalibration && entry.IsCalibration)
                    {
                        continue;
                    }
                    if (!includeBaseline && string.Equals(entry.Id, BaselineBotId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    selected.Add(entry);
                }
                if (selected.Count == 0)
                {
                    throw new ArgumentException("Bot selection resolved to zero bots.");
                }
                return selected;
            }

            string[] tokens = botsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0)
            {
                throw new ArgumentException("Bot selection cannot be empty.", nameof(botsArg));
            }

            var result = new List<BotRegistryEntry>(tokens.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string token in tokens)
            {
                if (!TryGetEntry(token, out var found))
                {
                    throw new ArgumentException(
                        $"Unknown bot id '{token}'. Available bots: {FormatAvailableIds()}.",
                        nameof(botsArg));
                }
                if (seen.Add(found.Id))
                {
                    result.Add(found);
                }
            }

            return result;
        }

        public static bool IsValidBotId(string? id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        public static string FormatAvailableIds()
        {
            var ids = new string[AllEntries.Count];
            for (int i = 0; i < AllEntries.Count; i++)
            {
                ids[i] = AllEntries[i].Id;
            }
            return string.Join(", ", ids);
        }

        public static IReadOnlyList<BotRegistryEntry> BuildValidatedEntries(
            IEnumerable<(Type Type, Func<IBotBrain> Factory)> sources,
            IEnumerable<BotRegistryEntry>? configuredEntries = null)
        {
            var entries = new List<BotRegistryEntry>();
            var byId = new Dictionary<string, Type>(StringComparer.Ordinal);

            foreach (var (type, factory) in sources)
            {
                IBotBrain probe = factory();
                string id = probe.Id;
                if (!IsValidBotId(id))
                {
                    throw new InvalidOperationException(
                        $"Bot brain '{type.FullName}' returned invalid Id '{id}'. Ids must match ^[a-z0-9_]+$.");
                }
                if (byId.TryGetValue(id, out var existingType))
                {
                    throw new InvalidOperationException(
                        $"Duplicate bot Id '{id}' registered by '{existingType.FullName}' and '{type.FullName}'.");
                }

                var meta = Attribute.GetCustomAttribute(type, typeof(BotMetadataAttribute)) as BotMetadataAttribute;
                bool isCalibration = meta?.IsCalibration ?? false;
                string arch = !string.IsNullOrWhiteSpace(meta?.Architecture) ? meta!.Architecture : BrainArchitectureId.Legacy;
                string strat = !string.IsNullOrWhiteSpace(meta?.Strategy)
                    ? meta!.Strategy
                    : (string.Equals(id, BaselineBotId, StringComparison.Ordinal) ? "baseline" : "custom");
                bool isAnchor = (meta?.IsFrozenAnchor ?? false) || string.Equals(id, BaselineBotId, StringComparison.Ordinal);

                byId.Add(id, type);
                entries.Add(new BotRegistryEntry(id, isCalibration, type, factory, arch, strat, isAnchor));
            }

            if (configuredEntries is not null)
            {
                foreach (var item in configuredEntries)
                {
                    IBotBrain probe = item.Create();
                    string id = probe.Id;
                    if (!IsValidBotId(id) || !string.Equals(id, item.Id, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Configured bot entry '{item.Id}' returned mismatched/invalid Id '{id}'.");
                    }
                    if (byId.TryGetValue(id, out var existingType))
                    {
                        throw new InvalidOperationException(
                            $"Duplicate bot Id '{id}' registered by '{existingType.FullName}' and '{item.BrainType.FullName}'.");
                    }
                    byId.Add(id, item.BrainType);
                    entries.Add(item);
                }
            }

            entries.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
            return entries.AsReadOnly();
        }

        private static IReadOnlyList<BotRegistryEntry> DiscoverAll()
        {
            var sources = new List<(Type Type, Func<IBotBrain> Factory)>
            {
                (typeof(BaselineBotBrain), static () => new BaselineBotBrain())
            };

            var types = typeof(BotRegistry).Assembly.GetTypes();
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (!t.IsPublic || t.IsAbstract || t.IsInterface || !typeof(IBotBrain).IsAssignableFrom(t))
                {
                    continue;
                }
                if (t.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }

                Type captured = t;
                sources.Add((captured, () => (IBotBrain)Activator.CreateInstance(captured)!));
            }

            return BuildValidatedEntries(sources, StarterPresets.BuildRegistryEntries());
        }
    }
}
