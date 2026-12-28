using System;

namespace RustToDust.Core
{
    public readonly record struct ReinforcementRequest(
        int SlotIndex,
        int ContenderId,
        int GearTier,
        ChassisSpec Chassis,
        bool RetiresAliveSlot = false);

    public static class RingEscalation
    {
        public readonly record struct Tunables(
            float HuntersAggroStep,
            float MaxReinforceIntervalSec,
            float MinReinforceIntervalSec,
            float IntervalScaleAggro,
            float Tier1Aggro,
            float Tier2Aggro,
            float Tier3Aggro,
            float VtolAggro = 70.0f);

        // Single tunable escalation curve shared by ring enforcement and the future stronghold endgame.
        public static readonly Tunables Default = new(
            HuntersAggroStep: 12.0f,
            MaxReinforceIntervalSec: 4.0f,
            MinReinforceIntervalSec: 0.45f,
            IntervalScaleAggro: 180.0f,
            Tier1Aggro: 24.0f,
            Tier2Aggro: 70.0f,
            Tier3Aggro: 140.0f);

        public static int HuntersAllowed(float aggro)
        {
            if (!float.IsFinite(aggro) || aggro <= 0f)
            {
                return 1;
            }
            return 1 + (int)(aggro / Default.HuntersAggroStep);
        }

        public static float ReinforceIntervalSec(float aggro)
        {
            if (!float.IsFinite(aggro) || aggro <= 0f)
            {
                return Default.MaxReinforceIntervalSec;
            }
            float t = Math.Clamp(aggro / Default.IntervalScaleAggro, 0f, 1f);
            return Default.MaxReinforceIntervalSec
                 + (Default.MinReinforceIntervalSec - Default.MaxReinforceIntervalSec) * t;
        }

        public static int ReinforceGearTier(float aggro)
        {
            if (!float.IsFinite(aggro) || aggro < Default.Tier1Aggro) return 0;
            if (aggro < Default.Tier2Aggro) return 1;
            if (aggro < Default.Tier3Aggro) return 2;
            return 3;
        }

        // Airborne Condor reinforcements are always Tourist/Patron (tier <= 2), never Exemplar (tier 3).
        public static int ReinforceGearTier(float aggro, bool airborne) =>
            airborne ? Math.Min(ReinforceGearTier(aggro), 2) : ReinforceGearTier(aggro);

        public static ChassisSpec ReinforceChassis(float aggro) => ReinforceGearTier(aggro) switch
        {
            0 => Catalog.Raptor,
            1 => Catalog.Breaker,
            2 => Catalog.Bastion,
            _ => Catalog.Anvil
        };

        public static ChassisSpec ReinforceChassis(float aggro, bool airborne) =>
            airborne ? Catalog.Condor : ReinforceChassis(aggro);
    }
}
