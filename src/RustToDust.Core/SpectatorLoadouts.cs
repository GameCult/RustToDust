using System;

namespace RustToDust.Core
{
    public static class SpectatorLoadouts
    {
        private static readonly WeaponArchetypeKind[] Compact1x1DirectArchetypes =
        {
            WeaponArchetypeKind.FlakBurstCannon,
            WeaponArchetypeKind.PulsedBeamSweeper,
            WeaponArchetypeKind.ThermalOverloadOrb,
            WeaponArchetypeKind.PointDefenseWeb
        };

        // Exemplars are honorable duelists: no ambush beams, PD-webs, or loitering drones.
        private static readonly WeaponArchetypeKind[] Exemplar1x1Archetypes =
        {
            WeaponArchetypeKind.FlakBurstCannon,
            WeaponArchetypeKind.ThermalOverloadOrb
        };

        private static readonly WeaponArchetypeKind[] ExemplarFairArchetypes =
        {
            WeaponArchetypeKind.RotaryAutocannon,
            WeaponArchetypeKind.FlakBurstCannon,
            WeaponArchetypeKind.SabotSlugCannon,
            WeaponArchetypeKind.HypervelocityGaussRail,
            WeaponArchetypeKind.PlasmaPoolMortar
        };

        public static int EffectiveGearTier(int gearTier, ChassisSpec chassis)
        {
            ArgumentNullException.ThrowIfNull(chassis);
            int clamped = Math.Clamp(gearTier, 0, 3);
            // Airborne Condor reinforcements are always Tourist/Patron, never Exemplar.
            return chassis.IsVtol ? Math.Min(clamped, 2) : clamped;
        }

        public static SpectatorTier TierForGearTier(int gearTier) => Math.Clamp(gearTier, 0, 3) switch
        {
            0 => SpectatorTier.Tourist,
            1 or 2 => SpectatorTier.Patron,
            _ => SpectatorTier.Exemplar
        };

        public static (float RadarSignature, float AimSpreadRad, float MaxSpeed, float PreferredRange) GetTierDefaults(
            SpectatorTier tier,
            ChassisSpec chassis)
        {
            ArgumentNullException.ThrowIfNull(chassis);
            return tier switch
            {
                SpectatorTier.Tourist => (1.0f, 0.14f, 18f, 95f),
                SpectatorTier.Patron => (0.6f, 0.055f, 26f, 82f),
                _ => (0.18f, 0.006f, chassis.MaxSpeed, 58f)
            };
        }

        public static ChassisGrid Build(int gearTier, ChassisSpec chassis, ulong seed)
        {
            ArgumentNullException.ThrowIfNull(chassis);
            int clampedTier = EffectiveGearTier(gearTier, chassis);
            var grid = new ChassisGrid(chassis);

            ModuleSpec preferredEngine = clampedTier switch
            {
                0 => Catalog.DieselCore,
                1 => Catalog.TurboCore,
                _ => Catalog.NobleCore
            };
            ModuleSpec preferredRadiator = clampedTier >= 2 ? Catalog.GoldRadiator : Catalog.CopperRad;
            ModuleSpec preferredArmor = clampedTier >= 2 ? Catalog.GildedPlate : Catalog.WeldedPlate;

            int weaponSlotIndex = 0;
            for (int i = 0; i < chassis.Hardpoints.Length; i++)
            {
                var hp = chassis.Hardpoints[i];
                switch (hp.Kind)
                {
                    case HardpointKind.Engine:
                        if (!grid.TryMount(preferredEngine, hp.Id))
                        {
                            grid.TryMount(Catalog.DieselCore, hp.Id);
                        }
                        break;

                    case HardpointKind.Radiator:
                        grid.TryMount(preferredRadiator, hp.Id);
                        break;

                    case HardpointKind.Armor:
                        grid.TryMount(preferredArmor, hp.Id);
                        break;

                    case HardpointKind.Weapon:
                    {
                        ulong slotSeed = Mix64(seed ^ ((ulong)(uint)(weaponSlotIndex + 1) * 0x9E3779B97F4A7C15UL));
                        ModuleSpec weapon = SelectProceduralWeapon(clampedTier, hp, slotSeed, weaponSlotIndex);
                        if (!grid.TryMount(weapon, hp.Id))
                        {
                            ModuleSpec fallback = clampedTier >= 2 ? Catalog.TouringPlasma : Catalog.Mg762;
                            grid.TryMount(fallback, hp.Id);
                        }
                        weaponSlotIndex++;
                        break;
                    }
                }
            }

            WeaponGroupRules.GenerateWeaponGroups(grid);
            return grid;
        }

        public static SpectatorState CreateSpectatorState(
            int id,
            int gearTier,
            ChassisSpec chassis,
            float angle,
            float ringOffset,
            int matchSeed,
            int serial)
        {
            int effectiveTier = EffectiveGearTier(gearTier, chassis);
            ulong loadoutSeed = Mix64((ulong)(uint)matchSeed ^ ((ulong)(uint)serial * 0xBF58476D1CE4E5B9UL));
            var grid = Build(effectiveTier, chassis, loadoutSeed);
            var tier = TierForGearTier(effectiveTier);
            var (radarSig, aimSpread, maxSpeed, prefRange) = GetTierDefaults(tier, chassis);

            return new SpectatorState(
                id: id,
                tier: tier,
                grid: grid,
                ringAngle: angle,
                ringOffset: ringOffset,
                radarSignature: radarSig,
                aimSpreadRad: aimSpread,
                maxSpeed: maxSpeed,
                preferredRange: prefRange);
        }

        private static ModuleSpec SelectProceduralWeapon(
            int gearTier,
            HardpointSpec hp,
            ulong slotSeed,
            int weaponSlotIndex)
        {
            bool isExemplar = TierForGearTier(gearTier) == SpectatorTier.Exemplar;
            if (isExemplar)
            {
                // Exemplars refuse Apex (tier 3) pay-to-win beams, PD webs, and loitering drones.
                const byte exemplarWeaponTier = 2;
                if (hp.Width == 1 && hp.Height == 1)
                {
                    var exArch1x1 = Exemplar1x1Archetypes[(int)((slotSeed >> 4) % (ulong)Exemplar1x1Archetypes.Length)];
                    byte exMfg1x1 = (byte)((int)exArch1x1 / 4);
                    return ProceduralWeaponGenerator.Generate(
                        new ProceduralWeaponKey(slotSeed, exMfg1x1, (byte)exArch1x1, exemplarWeaponTier, 0)).Module;
                }

                var exArch = ExemplarFairArchetypes[(int)((slotSeed + (ulong)(uint)weaponSlotIndex) % (ulong)ExemplarFairArchetypes.Length)];
                byte exMfg = (byte)((int)exArch / 4);
                return ProceduralWeaponGenerator.Generate(
                    new ProceduralWeaponKey(slotSeed, exMfg, (byte)exArch, exemplarWeaponTier, 0)).Module;
            }

            // Tourists and Patrons (including Condors) happily bring beam sweepers, PD webs, and high-tier gadgetry.
            if (hp.Width == 1 && hp.Height == 1)
            {
                int idx = Math.Min(gearTier, Compact1x1DirectArchetypes.Length - 1);
                if (gearTier >= 2)
                {
                    idx = 1 + (int)((slotSeed >> 4) % (ulong)(Compact1x1DirectArchetypes.Length - 1));
                }
                var arch = Compact1x1DirectArchetypes[idx];
                byte mfg = (byte)((int)arch / 4);
                var key = new ProceduralWeaponKey(slotSeed, mfg, (byte)arch, (byte)gearTier, 0);
                return ProceduralWeaponGenerator.Generate(key).Module;
            }

            // Use the same escalating manufacturer/tier pools contenders receive from wave gear.
            ManufacturerId mfgId = gearTier switch
            {
                0 => ManufacturerId.ScrapFrontier,
                1 => (slotSeed % 3) switch
                {
                    0 => ManufacturerId.ScrapFrontier,
                    1 => ManufacturerId.KorrathiIronworks,
                    _ => ManufacturerId.VexNineCollective
                },
                2 => ((slotSeed + (ulong)(uint)weaponSlotIndex) % 3) switch
                {
                    0 => ManufacturerId.KorrathiIronworks,
                    1 => ManufacturerId.VexNineCollective,
                    _ => ManufacturerId.AuralianOptics
                },
                _ => ((slotSeed + (ulong)(uint)weaponSlotIndex) % 4) switch
                {
                    0 => ManufacturerId.KorrathiIronworks,
                    1 => ManufacturerId.AuralianOptics,
                    2 => ManufacturerId.VexNineCollective,
                    _ => ManufacturerId.ThalassanForge
                }
            };

            return ProceduralWeaponGenerator.RollForManufacturer(mfgId, gearTier, slotSeed).Module;
        }

        private static ulong Mix64(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }
}
