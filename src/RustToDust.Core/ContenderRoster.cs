using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum ContenderRole
    {
        Demolitionist = 0,
        Sniper = 1,
        ThermalBrawler = 2,
        Flanker = 3,
        VtolAce = 4,
        Scrapper = 5,
        ZoneAnchor = 6,
        PointDefenseSentinel = 7
    }

    public enum BotWeaponAffinity
    {
        None = 0,
        Explosives = 1,
        Precision = 2,
        AutoBallistic = 3,
        ThermalBeam = 4,
        Scattergun = 5,
        AreaSaturation = 6,
        PointDefense = 7
    }

    public enum ContenderChassisPreference
    {
        Balanced = 0,
        LightAgile = 1,
        VtolHunter = 2,
        HeavySiege = 3
    }

    public readonly record struct ContenderTuning(
        float AimSpreadBiasRad = 0f,
        float DynamicSpreadMult = 1f,
        float ReactionDelaySec = 0f,
        float Aggression = 1f,
        float PreferredRangeBias = 0f,
        float ThermalHoldTarget = 0f,
        float CoolingWeight = 1f,
        float LootGreed = 1f,
        float ChassisUpgradeBias = 1f,
        float PodChassisBias = 0.45f,
        float DodgeSkill = 1f,
        float FlankSkill = 1f,
        float FocusSkill = 1f,
        BotWeaponAffinity WeaponAffinity = BotWeaponAffinity.None,
        ContenderChassisPreference ChassisPref = ContenderChassisPreference.Balanced)
    {
        public static readonly ContenderTuning Neutral = new(
            AimSpreadBiasRad: 0f,
            DynamicSpreadMult: 1f,
            ReactionDelaySec: 0f,
            Aggression: 1f,
            PreferredRangeBias: 0f,
            ThermalHoldTarget: 0f,
            CoolingWeight: 1f,
            LootGreed: 1f,
            ChassisUpgradeBias: 1f,
            PodChassisBias: 0.45f,
            DodgeSkill: 1f,
            FlankSkill: 1f,
            FocusSkill: 1f,
            WeaponAffinity: BotWeaponAffinity.None,
            ChassisPref: ContenderChassisPreference.Balanced);

        public bool IsNeutral =>
            AimSpreadBiasRad == 0f &&
            DynamicSpreadMult == 1f &&
            ReactionDelaySec == 0f &&
            Aggression == 1f &&
            PreferredRangeBias == 0f &&
            ThermalHoldTarget <= 0f &&
            CoolingWeight == 1f &&
            LootGreed == 1f &&
            ChassisUpgradeBias == 1f &&
            PodChassisBias == 0.45f &&
            DodgeSkill == 1f &&
            FlankSkill == 1f &&
            FocusSkill == 1f &&
            WeaponAffinity == BotWeaponAffinity.None &&
            ChassisPref == ContenderChassisPreference.Balanced;
    }

    public readonly record struct ContenderRpgStats(
        int Aim,
        int Aggro,
        int Cool,
        int Greed,
        int Craft)
    {
        public static ContenderRpgStats ProjectFrom(ContenderRole role, in ContenderTuning tuning)
        {
            float spreadScore = 54f - tuning.AimSpreadBiasRad * 1100f;
            float dynScore = (1.10f - tuning.DynamicSpreadMult) * 34f;
            float reactScore = (0.14f - tuning.ReactionDelaySec) * 44f;
            float focusAimBonus = (tuning.FocusSkill - 1f) * 14f;
            int aim = ClampStat(spreadScore + dynScore + reactScore + focusAimBonus);

            float aggroRaw = 48f
                + (tuning.Aggression - 1f) * 52f
                - tuning.PreferredRangeBias * 38f
                + (tuning.FlankSkill - 1f) * 12f
                + (role is ContenderRole.ThermalBrawler or ContenderRole.Flanker ? 4f : 0f);
            int aggro = ClampStat(aggroRaw);

            float effHold = tuning.ThermalHoldTarget > 0f
                ? tuning.ThermalHoldTarget
                : 0.80f;
            float coolRaw = 56f
                + (tuning.CoolingWeight - 1f) * 56f
                + (0.80f - effHold) * 145f;
            int cool = ClampStat(coolRaw);

            float greedRaw = 44f
                + (tuning.LootGreed - 1f) * 44f
                + (tuning.ChassisUpgradeBias - 1f) * 28f
                + (tuning.PodChassisBias - 0.45f) * 46f;
            int greed = ClampStat(greedRaw);

            float craftRaw = 50f
                + (tuning.DodgeSkill - 1f) * 36f
                + (tuning.FlankSkill - 1f) * 32f
                + (tuning.FocusSkill - 1f) * 24f;
            int craft = ClampStat(craftRaw);

            return new ContenderRpgStats(aim, aggro, cool, greed, craft);
        }

        private static int ClampStat(float raw) => Math.Clamp((int)MathF.Round(raw), 1, 99);
    }

    public sealed record ContenderProfile(
        string Callsign,
        ContenderRole Role,
        string RoleShortTag,
        string SlotKey,
        string WeaponShortTag,
        string SignatureTag,
        string Quip,
        ContenderTuning Tuning,
        ContenderRpgStats Stats);

    public static class ContenderRoster
    {
        public const int RosterSlotCapacity = 12;
        public const int MaxCallsignLength = 18;

        public static readonly string[] PromotedSlotKeys =
        {
            "behavior_tree__flank_ambush",
            "behavior_tree__kite_sniper",
            "behavior_tree__zone_controller",
            "goap__flank_ambush",
            "goap__salvage_scavenger",
            "goap__thermal_brawler",
            "utility__kite_sniper",
            "utility__thermal_brawler",
            "utility__zone_controller"
        };

        public static readonly IReadOnlyList<ContenderProfile> Profiles = BuildProfiles();

        private static readonly Dictionary<string, ContenderProfile> _byCallsign = BuildLookup(Profiles);

        public static bool TryGetByCallsign(string? callsign, out ContenderProfile profile)
        {
            if (!string.IsNullOrWhiteSpace(callsign) &&
                _byCallsign.TryGetValue(callsign.Trim(), out profile!))
            {
                return true;
            }
            profile = null!;
            return false;
        }

        public static ContenderProfile GetSlotAssignment(int seed, int slotId, int squadSize)
        {
            int slot = ((slotId % RosterSlotCapacity) + RosterSlotCapacity) % RosterSlotCapacity;
            Span<ContenderProfile> assigned = new ContenderProfile[RosterSlotCapacity];
            AssignMatchRoster(seed, squadSize, ReadOnlySpan<string?>.Empty, assigned);
            return assigned[slot];
        }

        public static void AssignLobbyDefaults(int seed, int squadSize, LobbySlotState[] slots)
        {
            if (slots is null || slots.Length == 0)
            {
                return;
            }

            int count = Math.Min(RosterSlotCapacity, slots.Length);
            Span<string?> humanCallsigns = new string?[count];
            for (int i = 0; i < count; i++)
            {
                humanCallsigns[i] = slots[i].IsHuman ? slots[i].Callsign : null;
            }

            Span<ContenderProfile> assigned = new ContenderProfile[RosterSlotCapacity];
            AssignMatchRoster(seed, squadSize, humanCallsigns, assigned);

            for (int i = 0; i < count; i++)
            {
                if (!slots[i].IsHuman)
                {
                    slots[i].Callsign = assigned[i].Callsign;
                }
            }
        }

        public static void AssignMatchRoster(
            int seed,
            int squadSize,
            ReadOnlySpan<string?> humanCallsigns,
            Span<ContenderProfile> outSlots)
        {
            int slotCount = Math.Min(RosterSlotCapacity, outSlots.Length);
            if (slotCount <= 0)
            {
                return;
            }

            int sqSize = Math.Clamp(squadSize, 1, 4);
            Span<int> rolePlan = stackalloc int[RosterSlotCapacity];
            ComputeMatchSlotPlan(seed, sqSize, simpleCount: 3, salt: 0x33u, rolePlan);

            int total = Profiles.Count;
            Span<int> castOrder = stackalloc int[total];
            BuildPermutation(castOrder, seed, 0xC37C2u);

            Span<bool> used = stackalloc bool[total];
            for (int h = 0; h < humanCallsigns.Length; h++)
            {
                string? raw = humanCallsigns[h];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }
                string trimmed = raw.Trim();
                for (int p = 0; p < total; p++)
                {
                    if (string.Equals(Profiles[p].Callsign, trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        used[p] = true;
                        break;
                    }
                }
            }

            Span<bool> slotFilled = stackalloc bool[slotCount];

            // Pass 1: match PromotedPresets SlotKey slots first so AI brains align 1:1 with character profiles.
            for (int s = 0; s < slotCount; s++)
            {
                int presetIdx = rolePlan[s];
                if (presetIdx < 0)
                {
                    continue;
                }

                string targetSlotKey = PromotedSlotKeys[presetIdx % PromotedSlotKeys.Length];
                for (int c = 0; c < total; c++)
                {
                    int idx = castOrder[c];
                    if (used[idx])
                    {
                        continue;
                    }
                    if (string.Equals(Profiles[idx].SlotKey, targetSlotKey, StringComparison.Ordinal))
                    {
                        used[idx] = true;
                        outSlots[s] = Profiles[idx];
                        slotFilled[s] = true;
                        break;
                    }
                }
            }

            // Pass 2: fill simple_tuned slots and any fallback slots with remaining unique cast members.
            for (int s = 0; s < slotCount; s++)
            {
                if (slotFilled[s])
                {
                    continue;
                }

                for (int c = 0; c < total; c++)
                {
                    int idx = castOrder[c];
                    if (!used[idx])
                    {
                        used[idx] = true;
                        outSlots[s] = Profiles[idx];
                        slotFilled[s] = true;
                        break;
                    }
                }
            }
        }

        public static void ComputeMatchSlotPlan(
            int matchSeed,
            int squadSize,
            int simpleCount,
            uint salt,
            Span<int> outTable)
        {
            int presetCount = PromotedSlotKeys.Length;
            Span<int> presetPerm = stackalloc int[presetCount];
            BuildPermutation(presetPerm, matchSeed, salt);

            int len = Math.Min(RosterSlotCapacity, outTable.Length);
            if (squadSize <= 1)
            {
                int presetSlots = Math.Max(0, len - simpleCount);
                for (int i = 0; i < presetSlots; i++)
                {
                    outTable[i] = presetPerm[i % presetCount];
                }
                for (int i = presetSlots; i < len; i++)
                {
                    outTable[i] = -1;
                }
                Shuffle(outTable[..len], matchSeed, salt ^ 0x9E37u);
                return;
            }

            int squadCount = Math.Max(1, (len + squadSize - 1) / squadSize);
            Span<int> squadOrder = stackalloc int[squadCount];
            for (int q = 0; q < squadCount; q++)
            {
                squadOrder[q] = q;
            }
            Shuffle(squadOrder, matchSeed, salt ^ 0x517Cu);

            Span<bool> isSimpleSlot = stackalloc bool[len];
            int assignedSimple = 0;
            for (int qIdx = 0; qIdx < squadCount && assignedSimple < simpleCount; qIdx++)
            {
                int q = squadOrder[qIdx];
                int baseSlot = q * squadSize;
                int memberSpan = Math.Min(squadSize, len - baseSlot);
                if (memberSpan <= 0)
                {
                    continue;
                }
                int memberPick = (int)(SplitMix64((uint)matchSeed, (uint)q, salt ^ 0xA5A5u) % (uint)memberSpan);
                isSimpleSlot[baseSlot + memberPick] = true;
                assignedSimple++;
            }

            int pCursor = 0;
            for (int i = 0; i < len; i++)
            {
                if (isSimpleSlot[i])
                {
                    outTable[i] = -1;
                }
                else
                {
                    outTable[i] = presetPerm[pCursor % presetCount];
                    pCursor++;
                }
            }
        }

        private static void BuildPermutation(Span<int> perm, int matchSeed, uint salt)
        {
            for (int i = 0; i < perm.Length; i++)
            {
                perm[i] = i;
            }
            Shuffle(perm, matchSeed, salt);
        }

        private static void Shuffle(Span<int> values, int matchSeed, uint salt)
        {
            for (int i = values.Length - 1; i > 0; i--)
            {
                int j = (int)(SplitMix64((uint)matchSeed, (uint)i, salt) % (uint)(i + 1));
                (values[i], values[j]) = (values[j], values[i]);
            }
        }

        private static ulong SplitMix64(uint a, uint b, uint salt)
        {
            ulong x = ((ulong)a << 32) | b;
            x ^= (ulong)salt * 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        private static Dictionary<string, ContenderProfile> BuildLookup(IReadOnlyList<ContenderProfile> list)
        {
            var dict = new Dictionary<string, ContenderProfile>(list.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                dict[list[i].Callsign] = list[i];
            }
            return dict;
        }

        private static ContenderProfile Make(
            string callsign,
            ContenderRole role,
            string roleShortTag,
            string slotKey,
            string weaponShortTag,
            string signatureTag,
            string quip,
            ContenderTuning tuning)
        {
            if (callsign.Length > MaxCallsignLength)
            {
                throw new InvalidOperationException($"Callsign '{callsign}' exceeds {MaxCallsignLength} chars.");
            }
            return new ContenderProfile(
                callsign,
                role,
                roleShortTag,
                slotKey,
                weaponShortTag,
                signatureTag,
                quip,
                tuning,
                ContenderRpgStats.ProjectFrom(role, in tuning));
        }

        private static IReadOnlyList<ContenderProfile> BuildProfiles() => new[]
        {
            // --- 5 Named Anchors ---
            Make(
                "Frags McGee",
                ContenderRole.Demolitionist, "DEMO", "goap__salvage_scavenger", "EXPL",
                "BOOM HOUND",
                "Aim's optional when the crater is forty feet wide.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.024f,
                    DynamicSpreadMult: 1.55f,
                    ReactionDelaySec: 0.36f,
                    Aggression: 1.24f,
                    PreferredRangeBias: -0.10f,
                    ThermalHoldTarget: 0.86f,
                    CoolingWeight: 0.90f,
                    LootGreed: 1.65f,
                    ChassisUpgradeBias: 1.25f,
                    PodChassisBias: 0.62f,
                    DodgeSkill: 0.85f,
                    FlankSkill: 0.95f,
                    FocusSkill: 0.85f,
                    WeaponAffinity: BotWeaponAffinity.Explosives,
                    ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Deadeye Vex",
                ContenderRole.Sniper, "SNIP", "utility__kite_sniper", "RAIL",
                "SURGICAL LOCK",
                "One ping, one clean line, zero wasted tungsten.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.010f,
                    DynamicSpreadMult: 0.62f,
                    ReactionDelaySec: 0.02f,
                    Aggression: 0.82f,
                    PreferredRangeBias: +0.20f,
                    ThermalHoldTarget: 0.78f,
                    CoolingWeight: 1.22f,
                    LootGreed: 0.92f,
                    ChassisUpgradeBias: 0.95f,
                    PodChassisBias: 0.40f,
                    DodgeSkill: 1.28f,
                    FlankSkill: 1.05f,
                    FocusSkill: 1.48f,
                    WeaponAffinity: BotWeaponAffinity.Precision,
                    ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Scrapper Jinx",
                ContenderRole.Scrapper, "SCRP", "goap__salvage_scavenger", "SCAT",
                "CHASSIS VULTURE",
                "Nice chassis. Shame I'm already bolting it to mine.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.008f,
                    DynamicSpreadMult: 1.18f,
                    ReactionDelaySec: 0.14f,
                    Aggression: 1.14f,
                    PreferredRangeBias: -0.12f,
                    ThermalHoldTarget: 0.84f,
                    CoolingWeight: 0.96f,
                    LootGreed: 1.85f,
                    ChassisUpgradeBias: 1.75f,
                    PodChassisBias: 0.82f,
                    DodgeSkill: 1.12f,
                    FlankSkill: 1.18f,
                    FocusSkill: 0.92f,
                    WeaponAffinity: BotWeaponAffinity.Scattergun,
                    ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Thermal Otto",
                ContenderRole.ThermalBrawler, "BRWL", "goap__thermal_brawler", "BEAM",
                "CORE REDLINER",
                "If the radiators aren't screaming, you're coasting.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.004f,
                    DynamicSpreadMult: 1.10f,
                    ReactionDelaySec: 0.10f,
                    Aggression: 1.46f,
                    PreferredRangeBias: -0.18f,
                    ThermalHoldTarget: 0.92f,
                    CoolingWeight: 0.62f,
                    LootGreed: 0.95f,
                    ChassisUpgradeBias: 1.10f,
                    PodChassisBias: 0.45f,
                    DodgeSkill: 0.82f,
                    FlankSkill: 0.98f,
                    FocusSkill: 1.12f,
                    WeaponAffinity: BotWeaponAffinity.ThermalBeam,
                    ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Baroness Clank",
                ContenderRole.ZoneAnchor, "ZONE", "behavior_tree__zone_controller", "AUTO",
                "HEAVY SIEGE",
                "Move my barricade and I'll weld you to the pavement.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.004f,
                    DynamicSpreadMult: 0.80f,
                    ReactionDelaySec: 0.08f,
                    Aggression: 0.94f,
                    PreferredRangeBias: +0.04f,
                    ThermalHoldTarget: 0.72f,
                    CoolingWeight: 1.38f,
                    LootGreed: 0.88f,
                    ChassisUpgradeBias: 1.30f,
                    PodChassisBias: 0.56f,
                    DodgeSkill: 0.96f,
                    FlankSkill: 0.85f,
                    FocusSkill: 1.35f,
                    WeaponAffinity: BotWeaponAffinity.AutoBallistic,
                    ChassisPref: ContenderChassisPreference.HeavySiege)),

            // --- 25 Distinct Cast Members across all 9 SlotKeys ---
            Make(
                "Razor Mara",
                ContenderRole.Flanker, "FLNK", "behavior_tree__flank_ambush", "AUTO",
                "SHADOW FLANK",
                "Stay wide. Never let them square their turret.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.002f, DynamicSpreadMult: 0.90f, ReactionDelaySec: 0.07f,
                    Aggression: 1.28f, PreferredRangeBias: -0.10f, ThermalHoldTarget: 0.80f, CoolingWeight: 1.08f,
                    LootGreed: 1.05f, ChassisUpgradeBias: 1.00f, PodChassisBias: 0.42f,
                    DodgeSkill: 1.32f, FlankSkill: 1.48f, FocusSkill: 1.10f,
                    WeaponAffinity: BotWeaponAffinity.AutoBallistic, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Ghost Kestrel",
                ContenderRole.VtolAce, "VTOL", "behavior_tree__flank_ambush", "SWRM",
                "SKY REAPER",
                "Look up. No, higher than that.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.003f, DynamicSpreadMult: 0.88f, ReactionDelaySec: 0.06f,
                    Aggression: 1.18f, PreferredRangeBias: +0.06f, ThermalHoldTarget: 0.76f, CoolingWeight: 1.16f,
                    LootGreed: 1.12f, ChassisUpgradeBias: 1.24f, PodChassisBias: 0.58f,
                    DodgeSkill: 1.44f, FlankSkill: 1.38f, FocusSkill: 1.18f,
                    WeaponAffinity: BotWeaponAffinity.AreaSaturation, ChassisPref: ContenderChassisPreference.VtolHunter)),

            Make(
                "Viper Vance",
                ContenderRole.Flanker, "FLNK", "behavior_tree__flank_ambush", "SCAT",
                "BLIND-SIDE",
                "Armor's thickest up front. I don't shoot the front.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.006f, DynamicSpreadMult: 1.08f, ReactionDelaySec: 0.09f,
                    Aggression: 1.36f, PreferredRangeBias: -0.16f, ThermalHoldTarget: 0.83f, CoolingWeight: 0.98f,
                    LootGreed: 1.18f, ChassisUpgradeBias: 1.05f, PodChassisBias: 0.46f,
                    DodgeSkill: 1.26f, FlankSkill: 1.45f, FocusSkill: 1.06f,
                    WeaponAffinity: BotWeaponAffinity.Scattergun, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Optic Nadir",
                ContenderRole.Sniper, "SNIP", "behavior_tree__kite_sniper", "RAIL",
                "ZERO DRIFT",
                "Three hundred meters and a cold barrel. Goodnight.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.009f, DynamicSpreadMult: 0.66f, ReactionDelaySec: 0.03f,
                    Aggression: 0.78f, PreferredRangeBias: +0.22f, ThermalHoldTarget: 0.74f, CoolingWeight: 1.30f,
                    LootGreed: 0.85f, ChassisUpgradeBias: 0.92f, PodChassisBias: 0.36f,
                    DodgeSkill: 1.20f, FlankSkill: 1.02f, FocusSkill: 1.42f,
                    WeaponAffinity: BotWeaponAffinity.Precision, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Boreal Ashe",
                ContenderRole.Sniper, "SNIP", "behavior_tree__kite_sniper", "RAIL",
                "ICE FINDER",
                "Motion is just math with extra smoke.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.007f, DynamicSpreadMult: 0.72f, ReactionDelaySec: 0.05f,
                    Aggression: 0.84f, PreferredRangeBias: +0.18f, ThermalHoldTarget: 0.69f, CoolingWeight: 1.44f,
                    LootGreed: 0.94f, ChassisUpgradeBias: 0.96f, PodChassisBias: 0.38f,
                    DodgeSkill: 1.22f, FlankSkill: 1.12f, FocusSkill: 1.36f,
                    WeaponAffinity: BotWeaponAffinity.Precision, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Hawkeye Sol",
                ContenderRole.VtolAce, "VTOL", "behavior_tree__kite_sniper", "RAIL",
                "ORBITAL LANCE",
                "Altitude buys angle. Angle buys cores.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.006f, DynamicSpreadMult: 0.78f, ReactionDelaySec: 0.05f,
                    Aggression: 0.96f, PreferredRangeBias: +0.16f, ThermalHoldTarget: 0.75f, CoolingWeight: 1.24f,
                    LootGreed: 1.04f, ChassisUpgradeBias: 1.32f, PodChassisBias: 0.64f,
                    DodgeSkill: 1.36f, FlankSkill: 1.24f, FocusSkill: 1.30f,
                    WeaponAffinity: BotWeaponAffinity.Precision, ChassisPref: ContenderChassisPreference.VtolHunter)),

            Make(
                "Bulwark Thane",
                ContenderRole.ZoneAnchor, "ZONE", "behavior_tree__zone_controller", "PD",
                "AEGIS WALL",
                "Launch your missiles. I enjoy the confetti.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.003f, DynamicSpreadMult: 0.84f, ReactionDelaySec: 0.08f,
                    Aggression: 0.88f, PreferredRangeBias: +0.02f, ThermalHoldTarget: 0.70f, CoolingWeight: 1.42f,
                    LootGreed: 0.90f, ChassisUpgradeBias: 1.36f, PodChassisBias: 0.58f,
                    DodgeSkill: 0.88f, FlankSkill: 0.78f, FocusSkill: 1.32f,
                    WeaponAffinity: BotWeaponAffinity.PointDefense, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Bastion Rook",
                ContenderRole.ZoneAnchor, "ZONE", "behavior_tree__zone_controller", "AUTO",
                "IRON WARDEN",
                "Hold the ridge. Let them bleed crossing the open.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.002f, DynamicSpreadMult: 0.86f, ReactionDelaySec: 0.09f,
                    Aggression: 0.96f, PreferredRangeBias: +0.06f, ThermalHoldTarget: 0.74f, CoolingWeight: 1.26f,
                    LootGreed: 0.96f, ChassisUpgradeBias: 1.28f, PodChassisBias: 0.54f,
                    DodgeSkill: 0.92f, FlankSkill: 0.82f, FocusSkill: 1.28f,
                    WeaponAffinity: BotWeaponAffinity.AutoBallistic, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Aegis Sera",
                ContenderRole.PointDefenseSentinel, "AEGS", "behavior_tree__zone_controller", "PD",
                "SKYWARDEN",
                "Nothing with a fuse lands inside my grid square.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.005f, DynamicSpreadMult: 0.76f, ReactionDelaySec: 0.04f,
                    Aggression: 0.90f, PreferredRangeBias: +0.08f, ThermalHoldTarget: 0.71f, CoolingWeight: 1.46f,
                    LootGreed: 1.02f, ChassisUpgradeBias: 1.15f, PodChassisBias: 0.48f,
                    DodgeSkill: 1.18f, FlankSkill: 0.96f, FocusSkill: 1.38f,
                    WeaponAffinity: BotWeaponAffinity.PointDefense, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Sable Rusk",
                ContenderRole.Flanker, "FLNK", "goap__flank_ambush", "SCAT",
                "AMBUSH PACK",
                "Dead engines don't turn.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.005f, DynamicSpreadMult: 1.04f, ReactionDelaySec: 0.08f,
                    Aggression: 1.32f, PreferredRangeBias: -0.14f, ThermalHoldTarget: 0.82f, CoolingWeight: 1.04f,
                    LootGreed: 1.14f, ChassisUpgradeBias: 1.08f, PodChassisBias: 0.44f,
                    DodgeSkill: 1.28f, FlankSkill: 1.42f, FocusSkill: 1.14f,
                    WeaponAffinity: BotWeaponAffinity.Scattergun, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Cinder Locke",
                ContenderRole.Demolitionist, "DEMO", "goap__flank_ambush", "EXPL",
                "BREACH CHARGE",
                "Cover just keeps the shrapnel tidy.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.012f, DynamicSpreadMult: 1.26f, ReactionDelaySec: 0.20f,
                    Aggression: 1.26f, PreferredRangeBias: -0.10f, ThermalHoldTarget: 0.85f, CoolingWeight: 0.92f,
                    LootGreed: 1.30f, ChassisUpgradeBias: 1.12f, PodChassisBias: 0.50f,
                    DodgeSkill: 1.06f, FlankSkill: 1.30f, FocusSkill: 1.04f,
                    WeaponAffinity: BotWeaponAffinity.Explosives, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Hexa Thorne",
                ContenderRole.Flanker, "FLNK", "goap__flank_ambush", "BEAM",
                "ARC STALKER",
                "Wait for the radiator bloom, then cut the spine.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.004f, DynamicSpreadMult: 0.86f, ReactionDelaySec: 0.06f,
                    Aggression: 1.20f, PreferredRangeBias: -0.04f, ThermalHoldTarget: 0.79f, CoolingWeight: 1.16f,
                    LootGreed: 1.08f, ChassisUpgradeBias: 1.06f, PodChassisBias: 0.44f,
                    DodgeSkill: 1.34f, FlankSkill: 1.40f, FocusSkill: 1.26f,
                    WeaponAffinity: BotWeaponAffinity.ThermalBeam, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Gasket Lou",
                ContenderRole.Scrapper, "SCRP", "goap__salvage_scavenger", "AUTO",
                "GREASE RAT",
                "Every wreck on this sand has a nicer gun than yours.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.006f, DynamicSpreadMult: 1.14f, ReactionDelaySec: 0.15f,
                    Aggression: 1.02f, PreferredRangeBias: -0.02f, ThermalHoldTarget: 0.77f, CoolingWeight: 1.14f,
                    LootGreed: 1.62f, ChassisUpgradeBias: 1.54f, PodChassisBias: 0.72f,
                    DodgeSkill: 1.14f, FlankSkill: 1.10f, FocusSkill: 0.96f,
                    WeaponAffinity: BotWeaponAffinity.AutoBallistic, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Midas Krill",
                ContenderRole.Scrapper, "SCRP", "goap__salvage_scavenger", "RAIL",
                "IMPERIAL PICKER",
                "Leave the junk. I only dive for gilded crates.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.003f, DynamicSpreadMult: 0.92f, ReactionDelaySec: 0.10f,
                    Aggression: 0.96f, PreferredRangeBias: +0.08f, ThermalHoldTarget: 0.78f, CoolingWeight: 1.18f,
                    LootGreed: 1.56f, ChassisUpgradeBias: 1.48f, PodChassisBias: 0.68f,
                    DodgeSkill: 1.22f, FlankSkill: 1.16f, FocusSkill: 1.18f,
                    WeaponAffinity: BotWeaponAffinity.Precision, ChassisPref: ContenderChassisPreference.VtolHunter)),

            Make(
                "Furnace Beck",
                ContenderRole.ThermalBrawler, "BRWL", "goap__thermal_brawler", "BEAM",
                "PLASMA BOIL",
                "Melt first, vent when the other guy's ash.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.003f, DynamicSpreadMult: 1.08f, ReactionDelaySec: 0.11f,
                    Aggression: 1.42f, PreferredRangeBias: -0.16f, ThermalHoldTarget: 0.91f, CoolingWeight: 0.68f,
                    LootGreed: 1.00f, ChassisUpgradeBias: 1.18f, PodChassisBias: 0.48f,
                    DodgeSkill: 0.86f, FlankSkill: 0.94f, FocusSkill: 1.16f,
                    WeaponAffinity: BotWeaponAffinity.ThermalBeam, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Kiln Valeria",
                ContenderRole.ThermalBrawler, "BRWL", "goap__thermal_brawler", "SCAT",
                "SLAG HAMMER",
                "Point blank at ninety percent heat. Right where I live.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.009f, DynamicSpreadMult: 1.22f, ReactionDelaySec: 0.14f,
                    Aggression: 1.48f, PreferredRangeBias: -0.20f, ThermalHoldTarget: 0.90f, CoolingWeight: 0.72f,
                    LootGreed: 1.06f, ChassisUpgradeBias: 1.20f, PodChassisBias: 0.50f,
                    DodgeSkill: 0.94f, FlankSkill: 1.08f, FocusSkill: 1.08f,
                    WeaponAffinity: BotWeaponAffinity.Scattergun, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Prism Kova",
                ContenderRole.Sniper, "SNIP", "utility__kite_sniper", "BEAM",
                "BEAM NEEDLE",
                "Clean optics never blink.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.008f, DynamicSpreadMult: 0.68f, ReactionDelaySec: 0.03f,
                    Aggression: 0.86f, PreferredRangeBias: +0.18f, ThermalHoldTarget: 0.76f, CoolingWeight: 1.28f,
                    LootGreed: 0.95f, ChassisUpgradeBias: 0.98f, PodChassisBias: 0.40f,
                    DodgeSkill: 1.24f, FlankSkill: 1.08f, FocusSkill: 1.40f,
                    WeaponAffinity: BotWeaponAffinity.ThermalBeam, ChassisPref: ContenderChassisPreference.LightAgile)),

            Make(
                "Falcon Yara",
                ContenderRole.VtolAce, "VTOL", "utility__kite_sniper", "SWRM",
                "ROTOR GHOST",
                "Chasing a VTOL through canyons is rough on your hull.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.002f, DynamicSpreadMult: 0.86f, ReactionDelaySec: 0.06f,
                    Aggression: 1.08f, PreferredRangeBias: +0.12f, ThermalHoldTarget: 0.77f, CoolingWeight: 1.20f,
                    LootGreed: 1.15f, ChassisUpgradeBias: 1.36f, PodChassisBias: 0.66f,
                    DodgeSkill: 1.46f, FlankSkill: 1.34f, FocusSkill: 1.22f,
                    WeaponAffinity: BotWeaponAffinity.AreaSaturation, ChassisPref: ContenderChassisPreference.VtolHunter)),

            Make(
                "Anvil Kors",
                ContenderRole.ThermalBrawler, "BRWL", "utility__thermal_brawler", "EXPL",
                "SIEGE BREAKER",
                "Why skirt the wall when you can walk straight in?",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.011f, DynamicSpreadMult: 1.28f, ReactionDelaySec: 0.18f,
                    Aggression: 1.40f, PreferredRangeBias: -0.15f, ThermalHoldTarget: 0.88f, CoolingWeight: 0.78f,
                    LootGreed: 1.10f, ChassisUpgradeBias: 1.38f, PodChassisBias: 0.56f,
                    DodgeSkill: 0.80f, FlankSkill: 0.84f, FocusSkill: 1.14f,
                    WeaponAffinity: BotWeaponAffinity.Explosives, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Pyre Halden",
                ContenderRole.ThermalBrawler, "BRWL", "utility__thermal_brawler", "BEAM",
                "BLISTER RUN",
                "Hot barrels mean someone else is having a worse day.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.002f, DynamicSpreadMult: 1.04f, ReactionDelaySec: 0.09f,
                    Aggression: 1.38f, PreferredRangeBias: -0.14f, ThermalHoldTarget: 0.91f, CoolingWeight: 0.66f,
                    LootGreed: 1.02f, ChassisUpgradeBias: 1.14f, PodChassisBias: 0.46f,
                    DodgeSkill: 0.92f, FlankSkill: 1.04f, FocusSkill: 1.16f,
                    WeaponAffinity: BotWeaponAffinity.ThermalBeam, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Crusher Dax",
                ContenderRole.ThermalBrawler, "BRWL", "utility__thermal_brawler", "SCAT",
                "CLOSE QUARTERS",
                "Step inside thirty meters and watch the armor peel.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.010f, DynamicSpreadMult: 1.24f, ReactionDelaySec: 0.15f,
                    Aggression: 1.44f, PreferredRangeBias: -0.22f, ThermalHoldTarget: 0.87f, CoolingWeight: 0.84f,
                    LootGreed: 1.08f, ChassisUpgradeBias: 1.26f, PodChassisBias: 0.52f,
                    DodgeSkill: 0.88f, FlankSkill: 1.02f, FocusSkill: 1.08f,
                    WeaponAffinity: BotWeaponAffinity.Scattergun, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Warden Voss",
                ContenderRole.PointDefenseSentinel, "AEGS", "utility__zone_controller", "PD",
                "FLAK DOME",
                "Swarm pods are just free target practice.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.005f, DynamicSpreadMult: 0.78f, ReactionDelaySec: 0.04f,
                    Aggression: 0.92f, PreferredRangeBias: +0.06f, ThermalHoldTarget: 0.72f, CoolingWeight: 1.40f,
                    LootGreed: 1.00f, ChassisUpgradeBias: 1.20f, PodChassisBias: 0.48f,
                    DodgeSkill: 1.16f, FlankSkill: 0.94f, FocusSkill: 1.36f,
                    WeaponAffinity: BotWeaponAffinity.PointDefense, ChassisPref: ContenderChassisPreference.Balanced)),

            Make(
                "Salvo Briggs",
                ContenderRole.Demolitionist, "DEMO", "utility__zone_controller", "SWRM",
                "MORTAR GRID",
                "Pick any coordinate. I already mailed it ordnance.",
                new ContenderTuning(
                    AimSpreadBiasRad: +0.014f, DynamicSpreadMult: 1.32f, ReactionDelaySec: 0.22f,
                    Aggression: 1.12f, PreferredRangeBias: +0.10f, ThermalHoldTarget: 0.82f, CoolingWeight: 1.06f,
                    LootGreed: 1.34f, ChassisUpgradeBias: 1.18f, PodChassisBias: 0.52f,
                    DodgeSkill: 0.94f, FlankSkill: 0.90f, FocusSkill: 1.06f,
                    WeaponAffinity: BotWeaponAffinity.AreaSaturation, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Marshal Orlov",
                ContenderRole.ZoneAnchor, "ZONE", "utility__zone_controller", "AUTO",
                "RING CAPTAIN",
                "Keep the storm at your back and crossfire in front.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.004f, DynamicSpreadMult: 0.82f, ReactionDelaySec: 0.06f,
                    Aggression: 1.04f, PreferredRangeBias: +0.04f, ThermalHoldTarget: 0.73f, CoolingWeight: 1.32f,
                    LootGreed: 0.98f, ChassisUpgradeBias: 1.24f, PodChassisBias: 0.50f,
                    DodgeSkill: 1.10f, FlankSkill: 1.06f, FocusSkill: 1.34f,
                    WeaponAffinity: BotWeaponAffinity.AutoBallistic, ChassisPref: ContenderChassisPreference.HeavySiege)),

            Make(
                "Cobalt Wren",
                ContenderRole.VtolAce, "VTOL", "utility__zone_controller", "PD",
                "INTERCEPTOR",
                "No pod touches dirt uncontested on my watch.",
                new ContenderTuning(
                    AimSpreadBiasRad: -0.004f, DynamicSpreadMult: 0.80f, ReactionDelaySec: 0.05f,
                    Aggression: 1.14f, PreferredRangeBias: +0.08f, ThermalHoldTarget: 0.75f, CoolingWeight: 1.26f,
                    LootGreed: 1.10f, ChassisUpgradeBias: 1.30f, PodChassisBias: 0.60f,
                    DodgeSkill: 1.42f, FlankSkill: 1.28f, FocusSkill: 1.24f,
                    WeaponAffinity: BotWeaponAffinity.PointDefense, ChassisPref: ContenderChassisPreference.VtolHunter))
        };
    }
}
