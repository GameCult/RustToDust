using System;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public readonly record struct LoadoutPreference(
        float RangeWeight = 1.0f,
        float DamageWeight = 1.0f,
        float CoolingWeight = 1.0f,
        float ArmorWeight = 1.0f)
    {
        public static readonly LoadoutPreference Balanced = new(1.0f, 1.0f, 1.0f, 1.0f);
    }

    public static class BotLoadoutHelpers
    {
        public static (int? CargoIndex, string? HardpointId) SelectCargoEquip(
            in BotObservation obs,
            LoadoutPreference preference = default)
        {
            if (obs.Cargo.Length == 0)
            {
                return (null, null);
            }

            if (preference.RangeWeight <= 0f && preference.DamageWeight <= 0f &&
                preference.CoolingWeight <= 0f && preference.ArmorWeight <= 0f)
            {
                preference = LoadoutPreference.Balanced;
            }

            var hps = obs.Self.Chassis.Hardpoints;

            // Pass 1: fill any empty compatible hardpoint with highest-scored cargo item
            int? bestEmptyCargo = null;
            string? bestEmptyHp = null;
            float bestEmptyScore = float.NegativeInfinity;

            for (int c = obs.Cargo.Length - 1; c >= 0; c--)
            {
                var item = obs.Cargo[c];
                float score = ScoreModule(item, preference);
                for (int h = 0; h < hps.Length; h++)
                {
                    var hp = hps[h];
                    if (!ChassisGrid.CanFit(hp, item))
                    {
                        continue;
                    }
                    if (FindMountedSpec(obs.Mounted, hp.Id) is null && score > bestEmptyScore)
                    {
                        bestEmptyScore = score;
                        bestEmptyCargo = c;
                        bestEmptyHp = hp.Id;
                    }
                }
            }

            if (bestEmptyCargo.HasValue)
            {
                return (bestEmptyCargo, bestEmptyHp);
            }

            // Pass 2: replace strictly inferior mounted modules
            int? bestSwapCargo = null;
            string? bestSwapHp = null;
            float bestSwapGain = 0.01f;

            for (int c = obs.Cargo.Length - 1; c >= 0; c--)
            {
                var item = obs.Cargo[c];
                float itemScore = ScoreModule(item, preference);
                for (int h = 0; h < hps.Length; h++)
                {
                    var hp = hps[h];
                    if (!ChassisGrid.CanFit(hp, item))
                    {
                        continue;
                    }
                    var mounted = FindMountedSpec(obs.Mounted, hp.Id);
                    if (mounted is null)
                    {
                        continue;
                    }
                    float mountedScore = ScoreModule(mounted, preference);
                    float gain = itemScore - mountedScore;
                    bool better = MatchRules.IsBetterModule(item, mounted) || gain > 8f;
                    if (better && gain > bestSwapGain)
                    {
                        bestSwapGain = gain;
                        bestSwapCargo = c;
                        bestSwapHp = hp.Id;
                    }
                }
            }

            return (bestSwapCargo, bestSwapHp);
        }

        public static float EvaluateDropUtility(
            in BotObservation obs,
            in BotVisibleDrop drop,
            float chassisUpgradeWeight = 1.0f,
            LoadoutPreference preference = default)
        {
            if (preference.RangeWeight <= 0f && preference.DamageWeight <= 0f &&
                preference.CoolingWeight <= 0f && preference.ArmorWeight <= 0f)
            {
                preference = LoadoutPreference.Balanced;
            }

            if (drop.Chassis is not null)
            {
                int currentScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
                int delta = drop.ChassisUpgradeScore - currentScore;
                if (delta <= 0)
                {
                    return 0f;
                }
                return Math.Clamp((0.45f + delta * 0.14f) * chassisUpgradeWeight, 0.1f, 2.5f);
            }

            if (drop.Module is not null)
            {
                var hps = obs.Self.Chassis.Hardpoints;
                float bestGain = 0f;
                float candScore = ScoreModule(drop.Module, preference);
                for (int h = 0; h < hps.Length; h++)
                {
                    var hp = hps[h];
                    if (!ChassisGrid.CanFit(hp, drop.Module))
                    {
                        continue;
                    }
                    var mounted = FindMountedSpec(obs.Mounted, hp.Id);
                    if (mounted is null)
                    {
                        bestGain = MathF.Max(bestGain, 0.85f + Math.Clamp(candScore * 0.005f, 0f, 0.5f));
                    }
                    else if (MatchRules.IsBetterModule(drop.Module, mounted))
                    {
                        float diff = MathF.Max(4f, candScore - ScoreModule(mounted, preference));
                        bestGain = MathF.Max(bestGain, Math.Clamp(0.35f + diff * 0.008f, 0.2f, 1.1f));
                    }
                }
                return bestGain;
            }

            return 0f;
        }

        /// <summary>
        /// Computes normalized Aetheria thermal plateau headroom in [0, 1] across operational weapons.
        /// 1.0 means cool/safe; 0.0 means at or past the thermal plateau stall threshold
        /// (OptimalTemp + PlateauWidth * 0.6f).
        /// </summary>
        public static float ComputeThermalHeadroom(ReadOnlySpan<BotMountedSlot> mounted, float fallbackThermalRatio)
        {
            float minHeadroom = 1f;
            bool foundWeapon = false;

            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                foundWeapon = true;
                float stallThreshold = m.Spec.OptimalTemp + m.Spec.PlateauWidth * 0.6f;
                float span = MathF.Max(15f, stallThreshold - m.Spec.MinTemp);
                float headroom = Math.Clamp((stallThreshold - m.CurrentTemp) / span, 0f, 1f);
                if (headroom < minHeadroom)
                {
                    minHeadroom = headroom;
                }
            }

            if (!foundWeapon)
            {
                return Math.Clamp(1f - fallbackThermalRatio, 0f, 1f);
            }
            return minHeadroom;
        }

        public static int CountOperationalWeapons(ReadOnlySpan<BotMountedSlot> mounted)
        {
            int count = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].IsOperational && mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        public static ModuleSpec? FindMountedSpec(ReadOnlySpan<BotMountedSlot> mounted, string hardpointId)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                if (string.Equals(mounted[i].HardpointId, hardpointId, StringComparison.Ordinal))
                {
                    return mounted[i].Spec;
                }
            }
            return null;
        }

        public static float ScoreModule(ModuleSpec spec, LoadoutPreference pref)
        {
            float imperialBonus = spec.IsImperial ? 25f : 0f;
            switch (spec.Kind)
            {
                case HardpointKind.Weapon:
                {
                    float dps = spec.WeaponDamage * MathF.Max(1, spec.BurstCount) / MathF.Max(0.05f, spec.FireCooldown);
                    float rangeScore = spec.WeaponRange * 0.16f * pref.RangeWeight;
                    float dmgScore = dps * 0.45f * pref.DamageWeight;
                    float heatPenalty = spec.HeatOutput * 0.04f;
                    return imperialBonus + dmgScore + rangeScore - heatPenalty;
                }
                case HardpointKind.Radiator:
                    return imperialBonus + spec.CoolingPower * 0.8f * pref.CoolingWeight;
                case HardpointKind.Armor:
                    return imperialBonus + spec.ArmorBonus * 0.6f * pref.ArmorWeight;
                case HardpointKind.Engine:
                    return imperialBonus + spec.ThrustBonus * 0.4f + spec.TurnBonus * 12f;
                default:
                    return imperialBonus + 10f;
            }
        }
    }
}
