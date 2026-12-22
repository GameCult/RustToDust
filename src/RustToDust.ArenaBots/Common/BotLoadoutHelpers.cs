using System;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public readonly record struct LoadoutPreference(
        float RangeWeight = 1.0f,
        float DamageWeight = 1.0f,
        float CoolingWeight = 1.0f,
        float ArmorWeight = 1.0f,
        BotWeaponAffinity WeaponAffinity = BotWeaponAffinity.None,
        ContenderChassisPreference ChassisPref = ContenderChassisPreference.Balanced,
        float LootGreed = 1.0f,
        float ChassisUpgradeBias = 1.0f)
    {
        public static readonly LoadoutPreference Balanced = new(1.0f, 1.0f, 1.0f, 1.0f);
    }

    public readonly record struct WeaponFirePlan(
        byte FireGroupMask,
        bool AnyWeaponToFire,
        bool AllUsableWeaponsHot,
        float AggregateThermalPressure,
        float MaxUsableWeaponRange);

    /// <summary>
    /// Per-weapon-group (G1..G6) hysteresis controller matching the Aetheria thermal plateau
    /// stall threshold (OptimalTemp + PlateauWidth * 0.6). Fires cool secondary weapon groups
    /// instead of silencing all guns when one primary group approaches stall.
    /// </summary>
    public struct BotThermalController
    {
        private byte _hotGroupMask;

        public void Reset() => _hotGroupMask = 0;

        public WeaponFirePlan Evaluate(
            in BotObservation obs,
            float targetDist,
            float aimPitchDeg,
            float holdRatio,
            float resumeRatio,
            bool killPush)
        {
            float safetyCeiling = obs.Self.MaxThermalRatio >= 1.02f ? obs.Self.MaxThermalRatio * 0.95f : 0f;
            byte coolMask = 0;
            int usableGroupCount = 0;
            int coolUsableGroupCount = 0;
            bool anyLockedUsable = false;
            float pressureSum = 0f;
            int pressureCount = 0;
            float maxUsableRange = 0f;
            bool checkPitch = float.IsFinite(aimPitchDeg);

            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                byte gBit = (byte)(1 << g);
                bool hasWeaponInGroup = false;
                bool hasUsableInGroup = false;
                float groupMaxRatio = 0f;

                for (int m = 0; m < obs.Mounted.Length; m++)
                {
                    ref readonly var slot = ref obs.Mounted[m];
                    if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }

                    if (slot.FireGroupMask == 0 || (slot.FireGroupMask & gBit) == 0)
                    {
                        continue;
                    }

                    if (slot.ThermalLocked || slot.CurrentPerformance <= 0.05f)
                    {
                        bool lockedInRange = targetDist <= slot.Spec.WeaponRange * 1.06f;
                        bool lockedInArc = !checkPitch || (aimPitchDeg >= slot.MinPitchDeg && aimPitchDeg <= slot.MaxPitchDeg);
                        if (lockedInRange && lockedInArc)
                        {
                            anyLockedUsable = true;
                        }
                        continue;
                    }

                    hasWeaponInGroup = true;
                    float stallThreshold = slot.Spec.OptimalTemp + slot.Spec.PlateauWidth * 0.6f;
                    float span = MathF.Max(15f, stallThreshold - ChassisGrid.AmbientTemp);
                    float ratio = Math.Clamp((slot.CurrentTemp - ChassisGrid.AmbientTemp) / span, 0f, 1.5f);
                    if (safetyCeiling > ratio)
                    {
                        ratio = safetyCeiling;
                    }
                    if (ratio > groupMaxRatio)
                    {
                        groupMaxRatio = ratio;
                    }

                    bool inRange = targetDist <= slot.Spec.WeaponRange * 1.06f;
                    bool inArc = !checkPitch || (aimPitchDeg >= slot.MinPitchDeg && aimPitchDeg <= slot.MaxPitchDeg);
                    if (inRange && inArc)
                    {
                        hasUsableInGroup = true;
                        if (slot.Spec.WeaponRange > maxUsableRange)
                        {
                            maxUsableRange = slot.Spec.WeaponRange;
                        }
                    }
                }

                if (!hasWeaponInGroup)
                {
                    _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                    continue;
                }

                bool isHot = (_hotGroupMask & gBit) != 0;
                if (groupMaxRatio >= holdRatio)
                {
                    isHot = true;
                }
                else if (groupMaxRatio <= resumeRatio)
                {
                    isHot = false;
                }

                if (isHot)
                {
                    _hotGroupMask |= gBit;
                }
                else
                {
                    _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                }

                if (hasUsableInGroup)
                {
                    usableGroupCount++;
                    pressureSum += groupMaxRatio;
                    pressureCount++;

                    bool allowKillPush = killPush && groupMaxRatio < 0.98f;
                    if (!isHot || allowKillPush)
                    {
                        coolMask |= gBit;
                        coolUsableGroupCount++;
                    }
                }
            }

            if (pressureCount == 0)
            {
                for (int m = 0; m < obs.Mounted.Length; m++)
                {
                    ref readonly var slot = ref obs.Mounted[m];
                    if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }
                    float stallThreshold = slot.Spec.OptimalTemp + slot.Spec.PlateauWidth * 0.6f;
                    float span = MathF.Max(15f, stallThreshold - ChassisGrid.AmbientTemp);
                    float ratio = Math.Clamp((slot.CurrentTemp - ChassisGrid.AmbientTemp) / span, 0f, 1.5f);
                    pressureSum += ratio;
                    pressureCount++;
                }
            }

            float aggregatePressure = pressureCount > 0
                ? Math.Clamp(pressureSum / pressureCount, 0f, 1.5f)
                : obs.Self.MaxThermalRatio;
            bool allUsableHot = (usableGroupCount > 0 || anyLockedUsable) && coolUsableGroupCount == 0;

            return new WeaponFirePlan(
                FireGroupMask: coolMask,
                AnyWeaponToFire: coolMask != 0,
                AllUsableWeaponsHot: allUsableHot,
                AggregateThermalPressure: aggregatePressure,
                MaxUsableWeaponRange: maxUsableRange > 0f ? maxUsableRange : BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted));
        }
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
                    bool isBetterByPower = MatchRules.IsBetterModule(item, mounted);
                    bool allowPreferenceOverride = item.Kind != HardpointKind.Weapon || !item.IsWideArc || mounted.IsWideArc;
                    bool better = isBetterByPower || (allowPreferenceOverride && gain > 8f);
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

        public static (bool HoldStationary, bool TriggerRepairPatch, bool TriggerNanokit) EvaluateStoredRepairIntent(
            in BotObservation obs,
            bool emergencyThreat,
            bool takingRecentHits = false)
        {
            if (obs.Self.InDropPod)
            {
                return (false, false, false);
            }

            bool isChannelingNano = obs.Self.RepairChannelKind == FieldRepairKind.InstantCoreKit;
            bool isChannelingPatch = obs.Self.RepairChannelKind == FieldRepairKind.SlowPatch;
            if (isChannelingPatch)
            {
                return (false, false, false);
            }

            float coreRatio = obs.Self.MaxCoreHp > 0f ? obs.Self.CoreHp / obs.Self.MaxCoreHp : 1f;
            float armorRatio = obs.Self.TotalArmorRatio;
            bool hasActiveNano = obs.Self.ActiveHoTKind == FieldRepairKind.InstantCoreKit && obs.Self.ActiveHoTRemainingSec > 0f;
            bool hasActiveHoT = obs.Self.ActiveHoTRemainingSec > 0f;

            // Quick Patch is mobile-friendly (0.5s, never cancels on move or damage):
            // pop it under fire or while evading whenever health_ratio < 0.75 (or armor < 0.80) and no HoT is active.
            if (!isChannelingNano && !hasActiveHoT && obs.Self.StoredRepairPatches > 0 && (coreRatio < 0.75f || armorRatio < 0.80f))
            {
                return (false, true, false);
            }

            if (emergencyThreat || takingRecentHits)
            {
                return (false, false, false);
            }

            bool damaged = obs.Self.CoreHp < obs.Self.MaxCoreHp - 0.5f || obs.Self.TotalArmorRatio < 0.995f;
            if (!isChannelingNano && (!damaged || obs.Self.StoredNanokits == 0))
            {
                return (false, false, false);
            }

            bool isCritical = coreRatio < 0.55f || armorRatio < 0.40f;
            if (!isChannelingNano)
            {
                bool wantsNano = !hasActiveNano && obs.Self.StoredNanokits > 0 && (coreRatio < 0.85f || armorRatio < 0.80f);
                if (!wantsNano)
                {
                    return (false, false, false);
                }
            }

            float eyeX = obs.Self.Position.X;
            float eyeY = obs.Self.Chassis is not null
                ? MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis)
                : obs.Self.Position.Y + 1.5f;
            float eyeZ = obs.Self.Position.Z;
            float threatDist = isChannelingNano ? 20f : (isCritical ? 28f : 55f);
            float threatDistSq = threatDist * threatDist;
            const float losThreatDistSq = 260f * 260f;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                if (foe.SquadId == obs.Self.SquadId)
                {
                    continue;
                }
                float dx = foe.Position.X - obs.Self.Position.X;
                float dz = foe.Position.Z - obs.Self.Position.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq <= threatDistSq)
                {
                    return (false, false, false);
                }
                if (dSq <= losThreatDistSq &&
                    obs.World is not null &&
                    obs.World.HasLineOfSight(eyeX, eyeY, eyeZ, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z))
                {
                    return (false, false, false);
                }
            }

            for (int i = 0; i < obs.VisibleSpectators.Length; i++)
            {
                ref readonly var sp = ref obs.VisibleSpectators[i];
                if (sp.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                float dx = sp.Position.X - obs.Self.Position.X;
                float dz = sp.Position.Z - obs.Self.Position.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq <= threatDistSq)
                {
                    return (false, false, false);
                }
                if (dSq <= losThreatDistSq &&
                    obs.World is not null &&
                    obs.World.HasLineOfSight(eyeX, eyeY, eyeZ, sp.AimPosition.X, sp.AimPosition.Y, sp.AimPosition.Z))
                {
                    return (false, false, false);
                }
            }

            if (isChannelingNano)
            {
                return (true, false, false);
            }

            bool canTriggerNano = obs.Self.Speed <= MatchRules.RepairChannelMaxHorizSpeedMps;
            return (true, false, canTriggerNano);
        }

        public static float EvaluateDropUtility(
            in BotObservation obs,
            in BotVisibleDrop drop,
            float chassisUpgradeWeight = 1.0f,
            LoadoutPreference preference = default,
            float ringBufferM = 28f)
        {
            if (preference.RangeWeight <= 0f && preference.DamageWeight <= 0f &&
                preference.CoolingWeight <= 0f && preference.ArmorWeight <= 0f)
            {
                preference = LoadoutPreference.Balanced;
            }

            float dx = drop.X - obs.Self.Position.X;
            float dz = drop.Z - obs.Self.Position.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);

            // Avoid suicidal drops surrounded closely by enemies at low durability
            float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;
            bool isInstantRepair = drop.RepairKind == FieldRepairKind.InstantCoreKit;
            if (selfDurability < 0.42f)
            {
                int nearbyFoes = 0;
                for (int i = 0; i < obs.VisibleContenders.Length; i++)
                {
                    ref readonly var foe = ref obs.VisibleContenders[i];
                    float fdx = foe.Position.X - drop.X;
                    float fdz = foe.Position.Z - drop.Z;
                    float fdSq = fdx * fdx + fdz * fdz;
                    if (!isInstantRepair && fdSq <= 28f * 28f && selfDurability < 0.30f && foe.CoreHpRatio > 0.45f)
                    {
                        return 0f;
                    }
                    if (fdSq <= 52f * 52f)
                    {
                        nearbyFoes++;
                    }
                }
                if (nearbyFoes >= 2)
                {
                    return 0f;
                }
            }

            float contestedMult = drop.IsContested ? 1.25f : 1.0f;

            float rawUtility = 0f;
            if (drop.RepairKind != FieldRepairKind.None)
            {
                float missing = 1f - selfDurability;
                if (missing < 0.06f)
                {
                    if (obs.Self.InDropPod)
                    {
                        return 0f;
                    }
                    if (drop.RepairKind == FieldRepairKind.InstantCoreKit &&
                        obs.Self.StoredNanokits < MatchRules.MaxStoredNanokits)
                    {
                        return 0.22f * contestedMult;
                    }
                    if (drop.RepairKind == FieldRepairKind.SlowPatch &&
                        obs.Self.StoredRepairPatches < MatchRules.MaxStoredRepairPatches)
                    {
                        return 0.14f * contestedMult;
                    }
                    return 0f;
                }
                if (drop.RepairKind == FieldRepairKind.SlowPatch)
                {
                    bool stackFull = obs.Self.StoredRepairPatches >= MatchRules.MaxStoredRepairPatches;
                    if (stackFull && obs.Self.ActiveHoTRemainingSec > 0f)
                    {
                        return 0f;
                    }
                    if (!stackFull && obs.Self.ActiveHoTRemainingSec > 2.5f && missing < 0.35f)
                    {
                        return 0.25f * contestedMult;
                    }
                    rawUtility = Math.Clamp(missing * 2.3f, 0.25f, 1.90f) * contestedMult;
                }
                else
                {
                    rawUtility = Math.Clamp(missing * 3.2f + (obs.Self.MaxThermalRatio > 0.72f ? 0.35f : 0f), 0.50f, 2.75f) * contestedMult;
                }
            }
            else
            {
                bool isStarterOrUnderarmed = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase) ||
                                             CountOperationalWeapons(obs.Mounted) < 2;

                if (drop.Chassis is not null)
                {
                    int currentScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
                    int delta = drop.ChassisUpgradeScore - currentScore;
                    if (delta <= 0)
                    {
                        return 0f;
                    }
                    float urgencyBoost = isStarterOrUnderarmed ? 1.35f : 1.0f;
                    float prefBias = preference.ChassisUpgradeBias > 0f ? preference.ChassisUpgradeBias : 1.0f;
                    float chassisPrefMult = GetChassisPreferenceMultiplier(drop.Chassis, preference.ChassisPref);
                    rawUtility = Math.Clamp((0.45f + delta * 0.14f) * chassisUpgradeWeight * prefBias * chassisPrefMult * urgencyBoost, 0.1f, 3.2f) * contestedMult;
                }
                else if (drop.Module is not null)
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
                        else if (MatchRules.IsBetterModule(drop.Module, mounted) ||
                                 (MatchesWeaponAffinity(drop.Module, preference.WeaponAffinity) &&
                                  !MatchesWeaponAffinity(mounted, preference.WeaponAffinity) &&
                                  candScore - ScoreModule(mounted, preference) > 8f))
                        {
                            float diff = MathF.Max(4f, candScore - ScoreModule(mounted, preference));
                            bestGain = MathF.Max(bestGain, Math.Clamp(0.35f + diff * 0.008f, 0.2f, 1.15f));
                        }
                    }
                    float baseGain = isStarterOrUnderarmed && bestGain > 0f
                        ? Math.Clamp(bestGain * 1.25f, 0f, 1.6f)
                        : bestGain;
                    float greed = preference.LootGreed > 0f ? preference.LootGreed : 1.0f;
                    rawUtility = baseGain * greed * contestedMult;
                }
            }

            if (rawUtility <= 0f)
            {
                return 0f;
            }

            return RingRisk.DiscountDropUtility(
                in obs,
                drop.X,
                drop.Z,
                rawUtility,
                drop.Chassis is not null,
                drop.RepairKind == FieldRepairKind.InstantCoreKit);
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

        public static bool MatchesWeaponAffinity(ModuleSpec spec, BotWeaponAffinity affinity)
        {
            if (spec is null || spec.Kind != HardpointKind.Weapon || affinity == BotWeaponAffinity.None)
            {
                return false;
            }

            if (affinity == BotWeaponAffinity.PointDefense)
            {
                return spec.IsWideArc ||
                       string.Equals(spec.Id, "pd_flak", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(spec.Id, "imperial_aegis_pd", StringComparison.OrdinalIgnoreCase) ||
                       spec.Procedural?.Archetype == WeaponArchetypeKind.PointDefenseWeb;
            }

            if (spec.IsWideArc)
            {
                return false;
            }

            if (spec.Procedural is { } proc)
            {
                return affinity switch
                {
                    BotWeaponAffinity.Explosives => proc.Archetype is
                        WeaponArchetypeKind.DumbRocketPod or
                        WeaponArchetypeKind.ClusterSiegeMortar or
                        WeaponArchetypeKind.GyrojetBunkerBuster or
                        WeaponArchetypeKind.SabotRocketSled or
                        WeaponArchetypeKind.MirvMineBlanket or
                        WeaponArchetypeKind.FlakBurstCannon,
                    BotWeaponAffinity.Precision => proc.Archetype is
                        WeaponArchetypeKind.HypervelocityGaussRail or
                        WeaponArchetypeKind.RailPlasmaBeam or
                        WeaponArchetypeKind.RefractingPrismLance or
                        WeaponArchetypeKind.SabotSlugCannon,
                    BotWeaponAffinity.AutoBallistic => proc.Archetype is
                        WeaponArchetypeKind.RotaryAutocannon,
                    BotWeaponAffinity.ThermalBeam => proc.Archetype is
                        WeaponArchetypeKind.PulsedBeamSweeper or
                        WeaponArchetypeKind.ArcDischargeLance or
                        WeaponArchetypeKind.ThermalOverloadOrb or
                        WeaponArchetypeKind.PlasmaPoolMortar or
                        WeaponArchetypeKind.LoiteringLaserDrone,
                    BotWeaponAffinity.Scattergun => proc.Archetype is
                        WeaponArchetypeKind.FlakBurstCannon or
                        WeaponArchetypeKind.MirvMineBlanket,
                    BotWeaponAffinity.AreaSaturation => proc.Archetype is
                        WeaponArchetypeKind.HomingSwarmPod or
                        WeaponArchetypeKind.AirburstProximitySwarm or
                        WeaponArchetypeKind.MirvMineBlanket or
                        WeaponArchetypeKind.ClusterSiegeMortar or
                        WeaponArchetypeKind.PlasmaPoolMortar or
                        WeaponArchetypeKind.SmartSpiderMineTrap or
                        WeaponArchetypeKind.DumbRocketPod,
                    _ => false
                };
            }

            return affinity switch
            {
                BotWeaponAffinity.Explosives => string.Equals(spec.Id, "recoilless", StringComparison.OrdinalIgnoreCase) ||
                                                string.Equals(spec.Id, "flak", StringComparison.OrdinalIgnoreCase) ||
                                                spec.VisualClassOverride == WeaponVisualClass.Explosive,
                BotWeaponAffinity.Precision => string.Equals(spec.Id, "gilded_lance", StringComparison.OrdinalIgnoreCase) ||
                                               (spec.WeaponRange >= 255f && spec.SpreadRad <= 0.02f),
                BotWeaponAffinity.AutoBallistic => string.Equals(spec.Id, "mg_762", StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(spec.Id, "autocannon", StringComparison.OrdinalIgnoreCase),
                BotWeaponAffinity.ThermalBeam => string.Equals(spec.Id, "touring_plasma", StringComparison.OrdinalIgnoreCase) ||
                                                 spec.VisualClassOverride == WeaponVisualClass.ThermalBeam,
                BotWeaponAffinity.Scattergun => string.Equals(spec.Id, "flak", StringComparison.OrdinalIgnoreCase) ||
                                                (spec.BurstCount >= 3 && spec.WeaponRange <= 200f),
                BotWeaponAffinity.AreaSaturation => spec.VisualClassOverride is WeaponVisualClass.RocketSalvo or WeaponVisualClass.SwarmSmart,
                _ => false
            };
        }

        public static float GetChassisPreferenceMultiplier(ChassisSpec spec, ContenderChassisPreference pref)
        {
            if (spec is null || pref == ContenderChassisPreference.Balanced)
            {
                return 1.0f;
            }

            int tier = Catalog.GetChassisUpgradeScore(spec);
            return pref switch
            {
                ContenderChassisPreference.VtolHunter => spec.IsVtol ? 1.32f : 0.92f,
                ContenderChassisPreference.LightAgile => (!spec.IsVtol && tier <= 6) || spec.IsVtol ? 1.24f : 0.88f,
                ContenderChassisPreference.HeavySiege => tier >= 9 ? 1.28f : 0.90f,
                _ => 1.0f
            };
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
                    float score = imperialBonus + dmgScore + rangeScore - heatPenalty;
                    if (spec.IsWideArc)
                    {
                        score *= pref.WeaponAffinity == BotWeaponAffinity.PointDefense ? 1.08f : 0.72f;
                    }
                    if (MatchesWeaponAffinity(spec, pref.WeaponAffinity))
                    {
                        score = score * 1.38f + 28f;
                    }
                    return score;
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
