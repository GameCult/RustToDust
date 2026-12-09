using System;
using System.Collections.Generic;
using System.Globalization;

namespace RustToDust.Core
{
    public readonly record struct CosmeticColorRgb(float R, float G, float B)
    {
        public static CosmeticColorRgb FromHex(string hex)
        {
            ReadOnlySpan<char> span = hex.AsSpan().Trim();
            if (span.StartsWith("#"))
            {
                span = span[1..];
            }
            if (span.Length != 6 ||
                !byte.TryParse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
                !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
                !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                throw new FormatException($"Invalid sRGB hex color '{hex}'.");
            }
            return new CosmeticColorRgb(r / 255f, g / 255f, b / 255f);
        }

        public CosmeticColorRgb ToLinear() => new(
            SrgbChannelToLinear(R),
            SrgbChannelToLinear(G),
            SrgbChannelToLinear(B));

        public static float SrgbChannelToLinear(float c)
        {
            float clamped = Math.Clamp(c, 0f, 1f);
            return clamped <= 0.04045f
                ? clamped / 12.92f
                : MathF.Pow((clamped + 0.055f) / 1.055f, 2.4f);
        }
    }

    public readonly record struct CosmeticPaletteSpec(
        CosmeticColorRgb ArmorSrgb,
        float ArmorMetallic,
        float ArmorRoughness,
        CosmeticColorRgb AccentSrgb,
        float AccentMetallic,
        float AccentRoughness,
        float AccentEmit,
        CosmeticColorRgb GlowSrgb,
        bool OverrideGlow)
    {
        public CosmeticColorRgb ArmorLinear => ArmorSrgb.ToLinear();
        public CosmeticColorRgb AccentLinear => AccentSrgb.ToLinear();
        public CosmeticColorRgb GlowLinear => GlowSrgb.ToLinear();
    }

    /// <summary>
    /// Visual-only cosmetic item definition. Strictly zero gameplay, mass, hitbox, or radar fields.
    /// </summary>
    public sealed record CosmeticDef(
        string Id,
        ushort ShortId,
        string DisplayName,
        CosmeticCategory Category,
        CosmeticSlot Slot,
        byte LutRow,
        CosmeticPaletteSpec? Palette);

    /// <summary>
    /// Single authoritative catalog of Cut 28a visual-only paint liveries, hull bolt-ons, and drop-pod accents.
    /// </summary>
    public static class CosmeticCatalog
    {
        public const string PodMatchLiveryId = "pod.match_livery";
        public const byte MinCustomLutRow = 20;
        public const byte MaxReservedLegacyLutRow = 16;

        public static readonly IReadOnlyList<CosmeticDef> All;
        public static readonly IReadOnlyDictionary<string, CosmeticDef> ById;
        public static readonly IReadOnlyDictionary<ushort, CosmeticDef> ByShortId;
        public static readonly IReadOnlyList<CosmeticDef> Liveries;
        public static readonly IReadOnlyList<CosmeticDef> DorsalBoltOns;
        public static readonly IReadOnlyList<CosmeticDef> ShoulderBoltOns;
        public static readonly IReadOnlyList<CosmeticDef> PodAccents;

        static CosmeticCatalog()
        {
            var items = new CosmeticDef[]
            {
                // 8 Paint Liveries (ShortId 101..108, LutRow 20..27)
                Livery(
                    "livery.alpine_whiteout", 101, "Alpine Whiteout", 20,
                    "#d8e0e4", 0.18f, 0.62f,
                    "#d85a24", 0.20f, 0.42f, 0.0f,
                    "#4ce8ff", overrideGlow: true),
                Livery(
                    "livery.valere_brass", 102, "Valere Brass", 21,
                    "#8c6238", 0.68f, 0.36f,
                    "#9e1f1f", 0.24f, 0.44f, 0.0f,
                    "#ffaa30", overrideGlow: true),
                Livery(
                    "livery.obsidian_crimson", 103, "Imperial Nightguard", 22,
                    "#1d2026", 0.46f, 0.38f,
                    "#c92828", 0.26f, 0.34f, 0.55f,
                    "#ff3040", overrideGlow: true),
                Livery(
                    "livery.korrathi_hazard", 104, "Korrathi Demolition", 23,
                    "#2b3036", 0.70f, 0.42f,
                    "#eb9c18", 0.16f, 0.40f, 0.0f,
                    "#ff7a1a", overrideGlow: true),
                Livery(
                    "livery.copperhead_desert", 105, "Sion Canyon Copper", 24,
                    "#a37b4b", 0.22f, 0.64f,
                    "#2f7d76", 0.38f, 0.48f, 0.0f,
                    "#ffd870", overrideGlow: true),
                Livery(
                    "livery.thalassan_cobalt", 106, "Thalassan Cobalt", 25,
                    "#1b3554", 0.62f, 0.34f,
                    "#b8c2cc", 0.86f, 0.26f, 0.0f,
                    "#38b6ff", overrideGlow: true),
                Livery(
                    "livery.vexnine_orchid", 107, "Vex-Nine Prototype", 26,
                    "#25232b", 0.32f, 0.52f,
                    "#8a3ee6", 0.30f, 0.34f, 0.35f,
                    "#84f532", overrideGlow: true),
                Livery(
                    "livery.auralian_ivory", 108, "Auralian Parade", 27,
                    "#ebe2ce", 0.16f, 0.32f,
                    "#e0b234", 0.88f, 0.24f, 0.0f,
                    "#42ecff", overrideGlow: true),

                // 4 Dorsal Hull Bolt-Ons (ShortId 201..204, LutRow 0 — inherit hull livery)
                BoltOn("bolton.imperial_halo", 201, "Imperial Laurel Beacon", CosmeticSlot.DorsalBoltOn),
                BoltOn("bolton.trophy_skull", 202, "Brokkr Brass Trophy Crest", CosmeticSlot.DorsalBoltOn),
                BoltOn("bolton.salvage_pennant", 203, "Welded Salvage Pennant", CosmeticSlot.DorsalBoltOn),
                BoltOn("bolton.twin_stacks", 204, "Twin-Stack Turbo Rig", CosmeticSlot.DorsalBoltOn),

                // 3 Shoulder / Flank Hull Bolt-Ons (ShortId 205..207, LutRow 0 — inherit hull livery)
                BoltOn("bolton.pauldron_vanes", 205, "Reactive Aero Vanes", CosmeticSlot.ShoulderBoltOn),
                BoltOn("bolton.flank_trophy_plates", 206, "Siege Tally Plaques", CosmeticSlot.ShoulderBoltOn),
                BoltOn("bolton.side_antennas", 207, "Command Whip & Nav Pods", CosmeticSlot.ShoulderBoltOn),

                // 5 Drop-Pod Accents (ShortId 301..305: 1 match-hull alias + 4 explicit LUT rows 30..33)
                new CosmeticDef(
                    PodMatchLiveryId, 301, "Match Hull Livery",
                    CosmeticCategory.DropPodAccent, CosmeticSlot.PodAccent,
                    LutRow: 0, Palette: null),
                PodAccent(
                    "pod.imperial_gold", 302, "Imperial Gold Pod", 30,
                    "#ebe2ce", 0.18f, 0.34f,
                    "#e0b234", 0.85f, 0.26f, 0.0f,
                    "#ffb840", overrideGlow: true),
                PodAccent(
                    "pod.hellfire_ember", 303, "Hellfire Ember Pod", 31,
                    "#1c1b20", 0.36f, 0.50f,
                    "#eb4b1c", 0.24f, 0.36f, 0.65f,
                    "#ff6824", overrideGlow: true),
                PodAccent(
                    "pod.glacier_cyan", 304, "Glacier Cyan Pod", 32,
                    "#b8ccd8", 0.22f, 0.54f,
                    "#24568a", 0.56f, 0.34f, 0.0f,
                    "#3de8ff", overrideGlow: true),
                PodAccent(
                    "pod.rust_salvage", 305, "Foundry Rust Pod", 33,
                    "#6e3d28", 0.34f, 0.64f,
                    "#e2a822", 0.18f, 0.42f, 0.0f,
                    "#58eb64", overrideGlow: true),
            };

            var byId = new Dictionary<string, CosmeticDef>(items.Length, StringComparer.Ordinal);
            var byShortId = new Dictionary<ushort, CosmeticDef>(items.Length);
            var liveries = new List<CosmeticDef>(8);
            var dorsals = new List<CosmeticDef>(4);
            var shoulders = new List<CosmeticDef>(3);
            var pods = new List<CosmeticDef>(5);

            for (int i = 0; i < items.Length; i++)
            {
                CosmeticDef def = items[i];
                byId.Add(def.Id, def);
                byShortId.Add(def.ShortId, def);
                switch (def.Slot)
                {
                    case CosmeticSlot.Livery:
                        liveries.Add(def);
                        break;
                    case CosmeticSlot.DorsalBoltOn:
                        dorsals.Add(def);
                        break;
                    case CosmeticSlot.ShoulderBoltOn:
                        shoulders.Add(def);
                        break;
                    case CosmeticSlot.PodAccent:
                        pods.Add(def);
                        break;
                }
            }

            All = Array.AsReadOnly(items);
            ById = byId;
            ByShortId = byShortId;
            Liveries = liveries.AsReadOnly();
            DorsalBoltOns = dorsals.AsReadOnly();
            ShoulderBoltOns = shoulders.AsReadOnly();
            PodAccents = pods.AsReadOnly();
        }

        public static bool TryGet(string? id, out CosmeticDef def)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                def = null!;
                return false;
            }
            return ById.TryGetValue(id.Trim(), out def!);
        }

        public static bool TryGetForSlot(string? id, CosmeticSlot expectedSlot, out CosmeticDef def)
        {
            if (TryGet(id, out def) && def.Slot == expectedSlot)
            {
                return true;
            }
            def = null!;
            return false;
        }

        public static CosmeticLoadout Sanitize(CosmeticLoadout? raw)
        {
            if (raw is null)
            {
                return CosmeticLoadout.Default;
            }

            string livery = SanitizeSlot(raw.LiveryId, CosmeticSlot.Livery);
            string dorsal = SanitizeSlot(raw.DorsalBoltOnId, CosmeticSlot.DorsalBoltOn);
            string shoulder = SanitizeSlot(raw.ShoulderBoltOnId, CosmeticSlot.ShoulderBoltOn);
            string pod = SanitizeSlot(raw.PodAccentId, CosmeticSlot.PodAccent);

            if (string.IsNullOrEmpty(livery) &&
                string.IsNullOrEmpty(dorsal) &&
                string.IsNullOrEmpty(shoulder) &&
                string.IsNullOrEmpty(pod))
            {
                return CosmeticLoadout.Default;
            }

            return new CosmeticLoadout
            {
                LiveryId = livery,
                DorsalBoltOnId = dorsal,
                ShoulderBoltOnId = shoulder,
                PodAccentId = pod
            };
        }

        /// <summary>
        /// Packs all 4 cosmetic slots into a single compact 64-bit wire value
        /// (<c>Livery | (Dorsal &lt;&lt; 16) | (Shoulder &lt;&lt; 32) | (Pod &lt;&lt; 48)</c>).
        /// Invalid or cross-slot IDs pack as <c>0</c>; stock/empty loadouts pack as <c>0UL</c>.
        /// </summary>
        public static ulong PackWire(CosmeticLoadout? loadout)
        {
            if (loadout is null || loadout.IsEmpty)
            {
                return 0UL;
            }

            ushort livery = TryGetForSlot(loadout.LiveryId, CosmeticSlot.Livery, out CosmeticDef lDef) ? lDef.ShortId : (ushort)0;
            ushort dorsal = TryGetForSlot(loadout.DorsalBoltOnId, CosmeticSlot.DorsalBoltOn, out CosmeticDef dDef) ? dDef.ShortId : (ushort)0;
            ushort shoulder = TryGetForSlot(loadout.ShoulderBoltOnId, CosmeticSlot.ShoulderBoltOn, out CosmeticDef sDef) ? sDef.ShortId : (ushort)0;
            ushort pod = TryGetForSlot(loadout.PodAccentId, CosmeticSlot.PodAccent, out CosmeticDef pDef) ? pDef.ShortId : (ushort)0;

            return (ulong)livery
                | ((ulong)dorsal << 16)
                | ((ulong)shoulder << 32)
                | ((ulong)pod << 48);
        }

        /// <summary>
        /// Unpacks a 64-bit wire cosmetic value through <see cref="ByShortId"/>, enforcing slot affinity
        /// and silently dropping unknown or cross-slot IDs. Returns <see cref="CosmeticLoadout.Default"/> for <c>0UL</c>.
        /// </summary>
        public static CosmeticLoadout UnpackWire(ulong packed)
        {
            if (packed == 0UL)
            {
                return CosmeticLoadout.Default;
            }

            string livery = UnpackWireSlot((ushort)(packed & 0xFFFFUL), CosmeticSlot.Livery);
            string dorsal = UnpackWireSlot((ushort)((packed >> 16) & 0xFFFFUL), CosmeticSlot.DorsalBoltOn);
            string shoulder = UnpackWireSlot((ushort)((packed >> 32) & 0xFFFFUL), CosmeticSlot.ShoulderBoltOn);
            string pod = UnpackWireSlot((ushort)((packed >> 48) & 0xFFFFUL), CosmeticSlot.PodAccent);

            if (string.IsNullOrEmpty(livery) &&
                string.IsNullOrEmpty(dorsal) &&
                string.IsNullOrEmpty(shoulder) &&
                string.IsNullOrEmpty(pod))
            {
                return CosmeticLoadout.Default;
            }

            return new CosmeticLoadout
            {
                LiveryId = livery,
                DorsalBoltOnId = dorsal,
                ShoulderBoltOnId = shoulder,
                PodAccentId = pod
            };
        }

        private static string UnpackWireSlot(ushort shortId, CosmeticSlot expectedSlot)
        {
            if (shortId != 0 &&
                ByShortId.TryGetValue(shortId, out CosmeticDef? def) &&
                def.Slot == expectedSlot)
            {
                return def.Id;
            }
            return string.Empty;
        }

        public static float ResolveHullRoleIndex(CosmeticLoadout? loadout, float fallbackRoleIndex)
        {
            if (loadout is not null &&
                TryGetForSlot(loadout.LiveryId, CosmeticSlot.Livery, out CosmeticDef def) &&
                def.LutRow >= MinCustomLutRow)
            {
                return def.LutRow;
            }
            return fallbackRoleIndex;
        }

        public static float ResolvePodRoleIndex(CosmeticLoadout? loadout, float fallbackRoleIndex)
        {
            if (loadout is null)
            {
                return fallbackRoleIndex;
            }

            if (TryGetForSlot(loadout.PodAccentId, CosmeticSlot.PodAccent, out CosmeticDef podDef))
            {
                if (podDef.LutRow >= MinCustomLutRow)
                {
                    return podDef.LutRow;
                }
                if (string.Equals(podDef.Id, PodMatchLiveryId, StringComparison.Ordinal))
                {
                    return ResolveHullRoleIndex(loadout, fallbackRoleIndex);
                }
            }

            return fallbackRoleIndex;
        }

        private static string SanitizeSlot(string? rawId, CosmeticSlot slot)
        {
            if (TryGetForSlot(rawId, slot, out CosmeticDef def))
            {
                return def.Id;
            }
            return string.Empty;
        }

        private static CosmeticDef Livery(
            string id, ushort shortId, string displayName, byte lutRow,
            string armorHex, float armorMet, float armorRgh,
            string accentHex, float accentMet, float accentRgh, float accentEmit,
            string glowHex, bool overrideGlow) =>
            new(
                id,
                shortId,
                displayName,
                CosmeticCategory.PaintLivery,
                CosmeticSlot.Livery,
                lutRow,
                new CosmeticPaletteSpec(
                    CosmeticColorRgb.FromHex(armorHex), armorMet, armorRgh,
                    CosmeticColorRgb.FromHex(accentHex), accentMet, accentRgh, accentEmit,
                    CosmeticColorRgb.FromHex(glowHex), overrideGlow));

        private static CosmeticDef BoltOn(string id, ushort shortId, string displayName, CosmeticSlot slot) =>
            new(
                id,
                shortId,
                displayName,
                CosmeticCategory.HullBoltOn,
                slot,
                LutRow: 0,
                Palette: null);

        private static CosmeticDef PodAccent(
            string id, ushort shortId, string displayName, byte lutRow,
            string armorHex, float armorMet, float armorRgh,
            string accentHex, float accentMet, float accentRgh, float accentEmit,
            string glowHex, bool overrideGlow) =>
            new(
                id,
                shortId,
                displayName,
                CosmeticCategory.DropPodAccent,
                CosmeticSlot.PodAccent,
                lutRow,
                new CosmeticPaletteSpec(
                    CosmeticColorRgb.FromHex(armorHex), armorMet, armorRgh,
                    CosmeticColorRgb.FromHex(accentHex), accentMet, accentRgh, accentEmit,
                    CosmeticColorRgb.FromHex(glowHex), overrideGlow));
    }
}
