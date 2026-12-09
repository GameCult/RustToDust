using System;
using System.Text.Json.Serialization;

namespace RustToDust.Core
{
    public enum CosmeticCategory : byte
    {
        PaintLivery = 0,
        HullBoltOn = 1,
        DropPodAccent = 2
    }

    public enum CosmeticSlot : byte
    {
        Livery = 0,
        DorsalBoltOn = 1,
        ShoulderBoltOn = 2,
        PodAccent = 3
    }

    /// <summary>
    /// Immutable visual-only cosmetic loadout across the 4 Cut 28a slots.
    /// Empty string (<c>""</c>) in any slot means Stock / None and produces bit-identical legacy visuals.
    /// Strictly non-gameplay: never read by physics, <c>Box3D</c>, <c>ChassisGrid</c>, hit-cells, or radar.
    /// </summary>
    public sealed record CosmeticLoadout
    {
        public static readonly CosmeticLoadout Default = new();

        [JsonPropertyName("liveryId")]
        public string LiveryId { get; init; } = string.Empty;

        [JsonPropertyName("dorsalBoltOnId")]
        public string DorsalBoltOnId { get; init; } = string.Empty;

        [JsonPropertyName("shoulderBoltOnId")]
        public string ShoulderBoltOnId { get; init; } = string.Empty;

        [JsonPropertyName("podAccentId")]
        public string PodAccentId { get; init; } = string.Empty;

        [JsonIgnore]
        public bool IsEmpty =>
            string.IsNullOrEmpty(LiveryId) &&
            string.IsNullOrEmpty(DorsalBoltOnId) &&
            string.IsNullOrEmpty(ShoulderBoltOnId) &&
            string.IsNullOrEmpty(PodAccentId);

        public string GetSlotId(CosmeticSlot slot) => slot switch
        {
            CosmeticSlot.Livery => LiveryId,
            CosmeticSlot.DorsalBoltOn => DorsalBoltOnId,
            CosmeticSlot.ShoulderBoltOn => ShoulderBoltOnId,
            CosmeticSlot.PodAccent => PodAccentId,
            _ => string.Empty
        };

        public CosmeticLoadout WithSlot(CosmeticSlot slot, string? id)
        {
            string safe = id ?? string.Empty;
            return slot switch
            {
                CosmeticSlot.Livery => this with { LiveryId = safe },
                CosmeticSlot.DorsalBoltOn => this with { DorsalBoltOnId = safe },
                CosmeticSlot.ShoulderBoltOn => this with { ShoulderBoltOnId = safe },
                CosmeticSlot.PodAccent => this with { PodAccentId = safe },
                _ => this
            };
        }
    }
}
