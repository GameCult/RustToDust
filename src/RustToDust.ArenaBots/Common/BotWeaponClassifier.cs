using System;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public enum BotWeaponArchetype
    {
        Skirmisher = 0,
        Sniper = 1,
        OrdnanceSkirmisher = 2,
        Brawler = 3,
        Support = 4
    }

    public readonly record struct WeaponLoadoutProfile(
        BotWeaponArchetype PrimaryArchetype,
        string EffectiveStrategyId,
        float OptimalStandOffRatio,
        float PrimaryReloadPeriodSec,
        float PrimaryRemainingCooldownSec,
        bool PrefersCornerPeek,
        float PrimaryWeaponRange,
        int WeaponCount);

    /// <summary>
    /// Zero-allocation classifier deriving live combat role, standoff ratio, and corner-peek
    /// cadence parameters from the bot's currently mounted operational weapons.
    /// </summary>
    public static class BotWeaponClassifier
    {
        public static BotWeaponArchetype ClassifyModule(ModuleSpec spec)
        {
            if (spec.IsWideArc)
            {
                return BotWeaponArchetype.Support;
            }

            if (spec.Procedural is { } proc)
            {
                return proc.Archetype switch
                {
                    WeaponArchetypeKind.HypervelocityGaussRail => BotWeaponArchetype.Sniper,
                    WeaponArchetypeKind.RailPlasmaBeam => BotWeaponArchetype.Sniper,
                    WeaponArchetypeKind.RefractingPrismLance => BotWeaponArchetype.Sniper,
                    WeaponArchetypeKind.SabotSlugCannon => BotWeaponArchetype.Sniper,
                    WeaponArchetypeKind.SabotRocketSled => BotWeaponArchetype.Sniper,
                    WeaponArchetypeKind.GyrojetBunkerBuster => BotWeaponArchetype.Sniper,

                    WeaponArchetypeKind.HomingSwarmPod => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.AirburstProximitySwarm => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.MirvMineBlanket => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.ClusterSiegeMortar => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.PlasmaPoolMortar => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.LoiteringLaserDrone => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.ThermalOverloadOrb => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.SmartSpiderMineTrap => BotWeaponArchetype.OrdnanceSkirmisher,
                    WeaponArchetypeKind.DumbRocketPod => BotWeaponArchetype.OrdnanceSkirmisher,

                    WeaponArchetypeKind.FlakBurstCannon => BotWeaponArchetype.Brawler,

                    WeaponArchetypeKind.PointDefenseWeb => BotWeaponArchetype.Support,

                    _ => BotWeaponArchetype.Skirmisher
                };
            }

            if (spec.WeaponRange >= 255f && spec.ProjectileSpeed >= 240f && spec.SpreadRad <= 0.020f)
            {
                return BotWeaponArchetype.Sniper;
            }

            if (spec.ProjectileSpeed > 0f && spec.ProjectileSpeed < 170f && spec.WeaponRange >= 170f)
            {
                return BotWeaponArchetype.OrdnanceSkirmisher;
            }

            if (spec.WeaponRange <= 170f)
            {
                return BotWeaponArchetype.Brawler;
            }

            return BotWeaponArchetype.Skirmisher;
        }

        public static WeaponLoadoutProfile Classify(
            ReadOnlySpan<BotMountedSlot> mounted,
            string configuredStrategyId)
        {
            float sniperWeight = 0f;
            float ordnanceWeight = 0f;
            float brawlerWeight = 0f;
            float skirmisherWeight = 0f;
            float supportWeight = 0f;

            int weaponCount = 0;

            BotWeaponArchetype bestNonSupportArch = BotWeaponArchetype.Skirmisher;
            float bestNonSupportScore = -1f;
            float bestNonSupportCooldown = 0.35f;
            float bestNonSupportRemaining = 0f;
            float bestNonSupportRange = 165f;

            float bestSupportScore = -1f;
            float bestSupportCooldown = 0.24f;
            float bestSupportRemaining = 0f;
            float bestSupportRange = 175f;

            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var slot = ref mounted[i];
                if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }

                weaponCount++;
                BotWeaponArchetype arch = ClassifyModule(slot.Spec);
                float power = MathF.Max(1f, MatchRules.GetModulePowerScore(slot.Spec));
                float weight = arch == BotWeaponArchetype.Support ? power * 0.25f : power;

                switch (arch)
                {
                    case BotWeaponArchetype.Sniper:
                        sniperWeight += weight;
                        break;
                    case BotWeaponArchetype.OrdnanceSkirmisher:
                        ordnanceWeight += weight;
                        break;
                    case BotWeaponArchetype.Brawler:
                        brawlerWeight += weight;
                        break;
                    case BotWeaponArchetype.Skirmisher:
                        skirmisherWeight += weight;
                        break;
                    default:
                        supportWeight += weight;
                        break;
                }

                if (arch == BotWeaponArchetype.Support)
                {
                    if (weight > bestSupportScore)
                    {
                        bestSupportScore = weight;
                        bestSupportCooldown = MathF.Max(0.10f, slot.Spec.FireCooldown);
                        bestSupportRemaining = MathF.Max(0f, slot.Cooldown);
                        bestSupportRange = slot.Spec.WeaponRange;
                    }
                }
                else
                {
                    float slotPriority = weight * (arch == BotWeaponArchetype.Sniper ? 1.08f : 1.0f);
                    if (slotPriority > bestNonSupportScore)
                    {
                        bestNonSupportScore = slotPriority;
                        bestNonSupportArch = arch;
                        bestNonSupportCooldown = MathF.Max(0.10f, slot.Spec.FireCooldown);
                        bestNonSupportRemaining = MathF.Max(0f, slot.Cooldown);
                        bestNonSupportRange = slot.Spec.WeaponRange;
                    }
                }
            }

            if (weaponCount == 0)
            {
                return new WeaponLoadoutProfile(
                    PrimaryArchetype: BotWeaponArchetype.Skirmisher,
                    EffectiveStrategyId: configuredStrategyId,
                    OptimalStandOffRatio: 0.62f,
                    PrimaryReloadPeriodSec: 0.35f,
                    PrimaryRemainingCooldownSec: 0f,
                    PrefersCornerPeek: false,
                    PrimaryWeaponRange: 165f,
                    WeaponCount: 0);
            }

            BotWeaponArchetype primaryArch;
            if (bestNonSupportScore < 0f)
            {
                primaryArch = BotWeaponArchetype.Support;
            }
            else
            {
                primaryArch = BotWeaponArchetype.Sniper;
                float bestBucket = sniperWeight * 1.06f;

                if (ordnanceWeight > bestBucket)
                {
                    bestBucket = ordnanceWeight;
                    primaryArch = BotWeaponArchetype.OrdnanceSkirmisher;
                }
                if (brawlerWeight > bestBucket)
                {
                    bestBucket = brawlerWeight;
                    primaryArch = BotWeaponArchetype.Brawler;
                }
                if (skirmisherWeight > bestBucket)
                {
                    primaryArch = BotWeaponArchetype.Skirmisher;
                }
            }

            // Pick reload cadence from the primary archetype's representative weapon when available
            float reloadPeriod = bestNonSupportScore >= 0f ? bestNonSupportCooldown : bestSupportCooldown;
            float remainingCd = bestNonSupportScore >= 0f ? bestNonSupportRemaining : bestSupportRemaining;
            float primaryRange = bestNonSupportScore >= 0f ? bestNonSupportRange : bestSupportRange;

            if (bestNonSupportScore >= 0f && primaryArch != bestNonSupportArch)
            {
                float bestArchSlotScore = -1f;
                for (int i = 0; i < mounted.Length; i++)
                {
                    ref readonly var slot = ref mounted[i];
                    if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }
                    if (ClassifyModule(slot.Spec) != primaryArch)
                    {
                        continue;
                    }
                    float s = MatchRules.GetModulePowerScore(slot.Spec);
                    if (s > bestArchSlotScore)
                    {
                        bestArchSlotScore = s;
                        reloadPeriod = MathF.Max(0.10f, slot.Spec.FireCooldown);
                        remainingCd = MathF.Max(0f, slot.Cooldown);
                        primaryRange = slot.Spec.WeaponRange;
                    }
                }
            }

            string effectiveStrategy = primaryArch switch
            {
                BotWeaponArchetype.Sniper => BotStrategyId.KiteSniper,
                BotWeaponArchetype.Brawler => string.Equals(configuredStrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal)
                    ? BotStrategyId.FlankAmbush
                    : BotStrategyId.ThermalBrawler,
                BotWeaponArchetype.OrdnanceSkirmisher => string.Equals(configuredStrategyId, BotStrategyId.KiteSniper, StringComparison.Ordinal)
                    ? BotStrategyId.KiteSniper
                    : BotStrategyId.ZoneController,
                BotWeaponArchetype.Skirmisher => string.Equals(configuredStrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal)
                    ? BotStrategyId.FlankAmbush
                    : BotStrategyId.ZoneController,
                _ => configuredStrategyId
            };

            float optimalRatio = primaryArch switch
            {
                BotWeaponArchetype.Sniper => 0.83f,
                BotWeaponArchetype.OrdnanceSkirmisher => 0.68f,
                BotWeaponArchetype.Brawler => 0.42f,
                BotWeaponArchetype.Skirmisher => 0.58f,
                _ => 0.60f
            };

            bool prefersCornerPeek = primaryArch switch
            {
                BotWeaponArchetype.Sniper => reloadPeriod >= 0.45f,
                BotWeaponArchetype.OrdnanceSkirmisher => reloadPeriod >= 0.65f,
                BotWeaponArchetype.Skirmisher => reloadPeriod >= 0.60f,
                _ => false
            };

            return new WeaponLoadoutProfile(
                PrimaryArchetype: primaryArch,
                EffectiveStrategyId: effectiveStrategy,
                OptimalStandOffRatio: optimalRatio,
                PrimaryReloadPeriodSec: reloadPeriod,
                PrimaryRemainingCooldownSec: remainingCd,
                PrefersCornerPeek: prefersCornerPeek,
                PrimaryWeaponRange: primaryRange,
                WeaponCount: weaponCount);
        }

        public static float BlendStandOffRatio(float configuredRatio, in WeaponLoadoutProfile profile)
        {
            if (profile.WeaponCount == 0)
            {
                return configuredRatio;
            }

            return profile.PrimaryArchetype switch
            {
                BotWeaponArchetype.Sniper => Math.Clamp(profile.OptimalStandOffRatio * 0.80f + configuredRatio * 0.20f, 0.78f, 0.88f),
                BotWeaponArchetype.Brawler => Math.Clamp(profile.OptimalStandOffRatio * 0.80f + configuredRatio * 0.20f, 0.32f, 0.50f),
                BotWeaponArchetype.OrdnanceSkirmisher => Math.Clamp(profile.OptimalStandOffRatio * 0.75f + configuredRatio * 0.25f, 0.56f, 0.76f),
                BotWeaponArchetype.Skirmisher => Math.Clamp(profile.OptimalStandOffRatio * 0.65f + configuredRatio * 0.35f, 0.45f, 0.72f),
                _ => configuredRatio
            };
        }
    }
}
