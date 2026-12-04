using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public static class Catalog
    {
        private static bool[] ParseMask(params string[] rows)
        {
            int h = rows.Length;
            int w = rows[0].Length;
            var mask = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    mask[y * w + x] = rows[y][x] == '#';
                }
            }
            return mask;
        }

        // ---------------- CHASSIS (6 PLAYABLE) ----------------

        public static readonly ChassisSpec Buggy = new(
            Id: "buggy",
            Name: "Dune Buggy",
            Plane: GridPlane.Dorsal,
            Width: 3,
            Height: 4,
            Mask: ParseMask(
                "###",
                "###",
                "###",
                "###"),
            Hardpoints: new[]
            {
                new HardpointSpec("wpn_roof", HardpointKind.Weapon, 1, 0, 1, 1, 5f),
                new HardpointSpec("eng_mid", HardpointKind.Engine, 1, 2, 1, 1, 5f),
                new HardpointSpec("rad_rear", HardpointKind.Radiator, 1, 3, 1, 1, 0f)
            },
            HullConductivity: 8f,
            BaseCellThermalMass: 10f,
            BaseCellArmor: 24f,
            MassKg: 950f,
            BaseThrust: 14500f,
            BaseTurnRate: 4.2f,
            MaxSpeed: 34f,
            HalfWidth: 1.05f,
            HalfHeight: 0.75f,
            HalfLength: 1.65f,
            CargoCapacity: 4);

        public static readonly ChassisSpec Technical = new(
            Id: "technical",
            Name: "Gun Truck",
            Plane: GridPlane.Dorsal,
            Width: 3,
            Height: 5,
            Mask: ParseMask(
                "###",
                "###",
                "###",
                "###",
                "###"),
            Hardpoints: new[]
            {
                new HardpointSpec("wpn_cab", HardpointKind.Weapon, 1, 0, 1, 1, 6f),
                new HardpointSpec("eng_hood", HardpointKind.Engine, 1, 1, 1, 1, 6f),
                new HardpointSpec("wpn_bed", HardpointKind.Weapon, 1, 2, 1, 2, 8f),
                new HardpointSpec("rad_tail", HardpointKind.Radiator, 2, 4, 1, 1, 0f),
                new HardpointSpec("arm_bumper", HardpointKind.Armor, 0, 0, 1, 1, 10f)
            },
            HullConductivity: 8.5f,
            BaseCellThermalMass: 13f,
            BaseCellArmor: 34f,
            MassKg: 1850f,
            BaseThrust: 23500f,
            BaseTurnRate: 3.3f,
            MaxSpeed: 29f,
            HalfWidth: 1.25f,
            HalfHeight: 0.95f,
            HalfLength: 2.3f,
            CargoCapacity: 6);

        public static readonly ChassisSpec Tank = new(
            Id: "tank",
            Name: "Ironclad Tank",
            Plane: GridPlane.Dorsal,
            Width: 4,
            Height: 5,
            Mask: ParseMask(
                "####",
                "####",
                "####",
                "####",
                "####"),
            Hardpoints: new[]
            {
                new HardpointSpec("arm_glacis", HardpointKind.Armor, 1, 0, 2, 1, 24f),
                new HardpointSpec("wpn_coax", HardpointKind.Weapon, 0, 1, 1, 1, 10f),
                new HardpointSpec("wpn_turret", HardpointKind.Weapon, 1, 1, 2, 2, 18f),
                new HardpointSpec("arm_skirt", HardpointKind.Armor, 0, 2, 1, 1, 16f),
                new HardpointSpec("eng_rear", HardpointKind.Engine, 1, 3, 2, 2, 10f),
                new HardpointSpec("rad_deck", HardpointKind.Radiator, 3, 3, 1, 1, 0f)
            },
            HullConductivity: 9.5f,
            BaseCellThermalMass: 18f,
            BaseCellArmor: 62f,
            MassKg: 4200f,
            BaseThrust: 38000f,
            BaseTurnRate: 2.1f,
            MaxSpeed: 20f,
            HalfWidth: 1.65f,
            HalfHeight: 1.1f,
            HalfLength: 2.65f,
            CargoCapacity: 8);

        public static readonly ChassisSpec Manticore = new(
            Id: "manticore",
            Name: "Manticore Quadruped",
            Plane: GridPlane.Dorsal,
            Width: 5,
            Height: 5,
            Mask: ParseMask(
                "#####",
                ".###.",
                "#####",
                ".###.",
                "#.#.#"),
            Hardpoints: new[]
            {
                new HardpointSpec("wpn_chin", HardpointKind.Weapon, 2, 0, 1, 1, 10f),
                new HardpointSpec("wpn_left", HardpointKind.Weapon, 0, 2, 1, 1, 8f),
                new HardpointSpec("wpn_right", HardpointKind.Weapon, 4, 2, 1, 1, 8f),
                new HardpointSpec("eng_core", HardpointKind.Engine, 2, 1, 1, 2, 12f),
                new HardpointSpec("rad_left", HardpointKind.Radiator, 1, 1, 1, 1, 4f),
                new HardpointSpec("rad_right", HardpointKind.Radiator, 3, 1, 1, 1, 4f),
                new HardpointSpec("arm_back", HardpointKind.Armor, 2, 3, 1, 1, 18f)
            },
            HullConductivity: 11f,
            BaseCellThermalMass: 15f,
            BaseCellArmor: 46f,
            MassKg: 2800f,
            BaseThrust: 34500f,
            BaseTurnRate: 3.6f,
            MaxSpeed: 26f,
            HalfWidth: 1.6f,
            HalfHeight: 1.35f,
            HalfLength: 2.1f,
            CargoCapacity: 7);

        public static readonly ChassisSpec Raptor = new(
            Id: "raptor",
            Name: "Raptor Biped",
            Plane: GridPlane.Coronal,
            Width: 5,
            Height: 6,
            Mask: ParseMask(
                "..#..",
                ".###.",
                "#####",
                "#.#.#",
                ".#.#.",
                ".#.#."),
            Hardpoints: new[]
            {
                new HardpointSpec("rad_lsh", HardpointKind.Radiator, 1, 1, 1, 1, 4f),
                new HardpointSpec("rad_rsh", HardpointKind.Radiator, 3, 1, 1, 1, 4f),
                new HardpointSpec("wpn_larm", HardpointKind.Weapon, 0, 2, 1, 2, 8f),
                new HardpointSpec("eng_chest", HardpointKind.Engine, 2, 2, 1, 2, 12f),
                new HardpointSpec("wpn_rarm", HardpointKind.Weapon, 4, 2, 1, 2, 8f)
            },
            HullConductivity: 10.5f,
            BaseCellThermalMass: 14f,
            BaseCellArmor: 42f,
            MassKg: 2300f,
            BaseThrust: 33000f,
            BaseTurnRate: 4.1f,
            MaxSpeed: 30f,
            HalfWidth: 1.35f,
            HalfHeight: 1.95f,
            HalfLength: 1.15f,
            CargoCapacity: 6);

        public static readonly ChassisSpec Paladin = new(
            Id: "paladin",
            Name: "Paladin Heavy Biped",
            Plane: GridPlane.Coronal,
            Width: 6,
            Height: 7,
            Mask: ParseMask(
                "..##..",
                ".####.",
                "######",
                "######",
                ".####.",
                ".#..#.",
                ".#..#."),
            Hardpoints: new[]
            {
                new HardpointSpec("wpn_lsh", HardpointKind.Weapon, 1, 1, 1, 1, 12f),
                new HardpointSpec("arm_collar", HardpointKind.Armor, 2, 1, 2, 1, 22f),
                new HardpointSpec("wpn_rsh", HardpointKind.Weapon, 4, 1, 1, 1, 12f),
                new HardpointSpec("wpn_larm", HardpointKind.Weapon, 0, 2, 1, 2, 12f),
                new HardpointSpec("eng_core", HardpointKind.Engine, 2, 2, 2, 2, 16f),
                new HardpointSpec("wpn_rarm", HardpointKind.Weapon, 5, 2, 1, 2, 12f),
                new HardpointSpec("rad_l", HardpointKind.Radiator, 1, 4, 1, 1, 6f),
                new HardpointSpec("arm_waist", HardpointKind.Armor, 2, 4, 2, 1, 20f),
                new HardpointSpec("rad_r", HardpointKind.Radiator, 4, 4, 1, 1, 6f)
            },
            HullConductivity: 11.5f,
            BaseCellThermalMass: 18f,
            BaseCellArmor: 58f,
            MassKg: 4100f,
            BaseThrust: 43000f,
            BaseTurnRate: 2.7f,
            MaxSpeed: 22f,
            HalfWidth: 1.75f,
            HalfHeight: 2.35f,
            HalfLength: 1.4f,
            CargoCapacity: 9);

        public static readonly IReadOnlyList<ChassisSpec> AllChassis = new[]
        {
            Buggy, Technical, Tank, Manticore, Raptor, Paladin
        };

        // ---------------- HUMAN SALVAGE MODULES (8) ----------------

        public static readonly ModuleSpec Mg762 = new(
            Id: "mg_762",
            Name: "7.62 Machine Gun",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 5f,
            Conductivity: 9f,
            OptimalTemp: 65f,
            PlateauWidth: 70f,
            MinTemp: 0f,
            MaxTemp: 155f,
            HeatOutput: 34f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 12f,
            WeaponRange: 165f,
            FireCooldown: 0.22f,
            ProjectileSpeed: 220f,
            SpreadRad: 0.035f,
            BurstCount: 1);

        public static readonly ModuleSpec Autocannon = new(
            Id: "autocannon",
            Name: "Twin 20mm Autocannon",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 2,
            IsImperial: false,
            ThermalMass: 10f,
            Conductivity: 10f,
            OptimalTemp: 75f,
            PlateauWidth: 70f,
            MinTemp: 0f,
            MaxTemp: 170f,
            HeatOutput: 75f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 22f,
            WeaponRange: 210f,
            FireCooldown: 0.34f,
            ProjectileSpeed: 250f,
            SpreadRad: 0.025f,
            BurstCount: 2);

        public static readonly ModuleSpec Flak = new(
            Id: "flak",
            Name: "Scrap Flak Scattergun",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 6f,
            Conductivity: 8f,
            OptimalTemp: 65f,
            PlateauWidth: 70f,
            MinTemp: 0f,
            MaxTemp: 165f,
            HeatOutput: 90f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 8.5f,
            WeaponRange: 105f,
            FireCooldown: 0.65f,
            ProjectileSpeed: 185f,
            SpreadRad: 0.14f,
            BurstCount: 5);

        public static readonly ModuleSpec Recoilless = new(
            Id: "recoilless",
            Name: "105mm Recoilless Rifle",
            Kind: HardpointKind.Weapon,
            Width: 2,
            Height: 2,
            IsImperial: false,
            ThermalMass: 18f,
            Conductivity: 11f,
            OptimalTemp: 75f,
            PlateauWidth: 80f,
            MinTemp: 0f,
            MaxTemp: 185f,
            HeatOutput: 190f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 85f,
            WeaponRange: 265f,
            FireCooldown: 1.45f,
            ProjectileSpeed: 280f,
            SpreadRad: 0.01f,
            BurstCount: 1);

        public static readonly ModuleSpec DieselCore = new(
            Id: "diesel_core",
            Name: "Salvaged Diesel Core",
            Kind: HardpointKind.Engine,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 9f,
            Conductivity: 9f,
            OptimalTemp: 60f,
            PlateauWidth: 80f,
            MinTemp: 0f,
            MaxTemp: 150f,
            HeatOutput: 45f,
            CoolingPower: 0f,
            ThrustBonus: 4500f,
            TurnBonus: 0.4f,
            ArmorBonus: 0f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly ModuleSpec TurboCore = new(
            Id: "turbo_core",
            Name: "Supercharged V8",
            Kind: HardpointKind.Engine,
            Width: 1,
            Height: 2,
            IsImperial: false,
            ThermalMass: 14f,
            Conductivity: 10f,
            OptimalTemp: 75f,
            PlateauWidth: 70f,
            MinTemp: 0f,
            MaxTemp: 170f,
            HeatOutput: 85f,
            CoolingPower: 0f,
            ThrustBonus: 12500f,
            TurnBonus: 0.9f,
            ArmorBonus: 0f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly ModuleSpec CopperRad = new(
            Id: "copper_rad",
            Name: "Copper Fin Radiator",
            Kind: HardpointKind.Radiator,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 6f,
            Conductivity: 15f,
            OptimalTemp: 85f,
            PlateauWidth: 90f,
            MinTemp: 0f,
            MaxTemp: 210f,
            HeatOutput: 0f,
            CoolingPower: 120f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly ModuleSpec WeldedPlate = new(
            Id: "welded_plate",
            Name: "Welded Scrap Plate",
            Kind: HardpointKind.Armor,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 12f,
            Conductivity: 6f,
            OptimalTemp: 60f,
            PlateauWidth: 120f,
            MinTemp: -20f,
            MaxTemp: 240f,
            HeatOutput: 0f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 45f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        // ---------------- IMPERIAL TOURIST HIGH-END MODULES (5) ----------------

        public static readonly ModuleSpec GildedLance = new(
            Id: "gilded_lance",
            Name: "Gilded Thermal Lance",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 2,
            IsImperial: true,
            ThermalMass: 11f,
            Conductivity: 14f,
            OptimalTemp: 90f,
            PlateauWidth: 80f,
            MinTemp: 0f,
            MaxTemp: 210f,
            HeatOutput: 95f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 54f,
            WeaponRange: 285f,
            FireCooldown: 0.55f,
            ProjectileSpeed: 400f,
            SpreadRad: 0.004f,
            BurstCount: 1);

        public static readonly ModuleSpec TouringPlasma = new(
            Id: "touring_plasma",
            Name: "Touring Plasma Repeater",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: true,
            ThermalMass: 8f,
            Conductivity: 14f,
            OptimalTemp: 95f,
            PlateauWidth: 80f,
            MinTemp: 0f,
            MaxTemp: 205f,
            HeatOutput: 68f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 26f,
            WeaponRange: 210f,
            FireCooldown: 0.18f,
            ProjectileSpeed: 310f,
            SpreadRad: 0.02f,
            BurstCount: 1);

        public static readonly ModuleSpec GoldRadiator = new(
            Id: "gold_radiator",
            Name: "Gold-Leaf Phase Radiator",
            Kind: HardpointKind.Radiator,
            Width: 1,
            Height: 1,
            IsImperial: true,
            ThermalMass: 7f,
            Conductivity: 24f,
            OptimalTemp: 100f,
            PlateauWidth: 110f,
            MinTemp: 0f,
            MaxTemp: 260f,
            HeatOutput: 0f,
            CoolingPower: 290f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly ModuleSpec NobleCore = new(
            Id: "noble_core",
            Name: "Overclocked Noble Core",
            Kind: HardpointKind.Engine,
            Width: 1,
            Height: 2,
            IsImperial: true,
            ThermalMass: 15f,
            Conductivity: 16f,
            OptimalTemp: 105f,
            PlateauWidth: 90f,
            MinTemp: 0f,
            MaxTemp: 225f,
            HeatOutput: 110f,
            CoolingPower: 0f,
            ThrustBonus: 19500f,
            TurnBonus: 1.45f,
            ArmorBonus: 0f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly ModuleSpec GildedPlate = new(
            Id: "gilded_plate",
            Name: "Gilded Ceramic Plate",
            Kind: HardpointKind.Armor,
            Width: 1,
            Height: 1,
            IsImperial: true,
            ThermalMass: 16f,
            Conductivity: 4f,
            OptimalTemp: 80f,
            PlateauWidth: 140f,
            MinTemp: -20f,
            MaxTemp: 280f,
            HeatOutput: 0f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 85f,
            WeaponDamage: 0f,
            WeaponRange: 0f,
            FireCooldown: 0f,
            ProjectileSpeed: 0f,
            SpreadRad: 0f,
            BurstCount: 0);

        public static readonly IReadOnlyList<ModuleSpec> HumanModules = new[]
        {
            Mg762, Autocannon, Flak, Recoilless, DieselCore, TurboCore, CopperRad, WeldedPlate
        };

        public static readonly IReadOnlyList<ModuleSpec> ImperialModules = new[]
        {
            GildedLance, TouringPlasma, GoldRadiator, NobleCore, GildedPlate
        };

        public static readonly IReadOnlyList<ModuleSpec> AllModules = new[]
        {
            Mg762, Autocannon, Flak, Recoilless, DieselCore, TurboCore, CopperRad, WeldedPlate,
            GildedLance, TouringPlasma, GoldRadiator, NobleCore, GildedPlate
        };

        public static ChassisGrid CreateStarterBuggy()
        {
            var grid = new ChassisGrid(Buggy);
            grid.TryMount(Mg762, "wpn_roof");
            grid.TryMount(DieselCore, "eng_mid");
            grid.TryMount(CopperRad, "rad_rear");
            return grid;
        }
    }
}
