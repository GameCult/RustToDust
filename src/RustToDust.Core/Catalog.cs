using System;
using System.Collections.Generic;
using System.Linq;

namespace RustToDust.Core
{
    public static class Catalog
    {
        private static readonly Dictionary<string, VehiclePackage> _packagesById;
        private static readonly Dictionary<string, ChassisSpec> _chassisById;
        private static readonly IReadOnlyList<ChassisSpec> _allChassis;

        static Catalog()
        {
            var loaded = VehicleCatalogLoader.LoadAll();
            _packagesById = new Dictionary<string, VehiclePackage>(StringComparer.OrdinalIgnoreCase);
            _chassisById = new Dictionary<string, ChassisSpec>(StringComparer.OrdinalIgnoreCase);
            var list = new List<ChassisSpec>(loaded.Count);

            foreach (var (pkg, spec) in loaded)
            {
                _packagesById[pkg.Id] = pkg;
                _chassisById[spec.Id] = spec;
                list.Add(spec);
            }

            _allChassis = list.AsReadOnly();
        }

        private static ChassisSpec RequireChassis(string id) =>
            _chassisById.TryGetValue(id, out var spec)
                ? spec
                : throw new KeyNotFoundException($"Missing chassis '{id}' in loaded vehicle.cc catalog.");

        // ---------------- CHASSIS (15 BROKKR PACKAGES LOADED FROM .CC) ----------------

        public static ChassisSpec Jackal => RequireChassis("jackal");
        public static ChassisSpec Mule => RequireChassis("mule");
        public static ChassisSpec Ferret => RequireChassis("ferret");
        public static ChassisSpec Hornet => RequireChassis("hornet");
        public static ChassisSpec Mammoth => RequireChassis("mammoth");
        public static ChassisSpec Ironclad => RequireChassis("ironclad");
        public static ChassisSpec Anvil => RequireChassis("anvil");
        public static ChassisSpec Condor => RequireChassis("condor");
        public static ChassisSpec Breaker => RequireChassis("breaker");
        public static ChassisSpec Paladin => RequireChassis("paladin");
        public static ChassisSpec Raptor => RequireChassis("raptor");
        public static ChassisSpec Manticore => RequireChassis("manticore");
        public static ChassisSpec Bastion => RequireChassis("bastion");
        public static ChassisSpec Spectre => RequireChassis("spectre");
        public static ChassisSpec Kestrel => RequireChassis("kestrel");

        // Backward-compatible aliases for legacy Cut 1/2 call sites
        public static ChassisSpec Buggy => Jackal;
        public static ChassisSpec Technical => Mule;
        public static ChassisSpec Tank => Anvil;

        public static IReadOnlyList<ChassisSpec> AllChassis => _allChassis;
        public static IReadOnlyDictionary<string, ChassisSpec> ChassisById => _chassisById;
        public static IReadOnlyDictionary<string, VehiclePackage> PackagesById => _packagesById;

        public static VehiclePackage? TryGetPackage(string id) =>
            _packagesById.TryGetValue(id, out var pkg) ? pkg : null;

        public static bool TryGetChassisSpecOrExemplar(string id, out ChassisSpec spec)
        {
            if (!string.IsNullOrEmpty(id) && _chassisById.TryGetValue(id, out spec!))
            {
                return true;
            }
            spec = null!;
            return false;
        }

        // ---------------- HUMAN SALVAGE MODULES (9) ----------------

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
            HeatOutput: 46f,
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
            HeatOutput: 95f,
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
            MaxTemp: 175f,
            HeatOutput: 76f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 14f,
            WeaponRange: 135f,
            FireCooldown: 0.52f,
            ProjectileSpeed: 220f,
            SpreadRad: 0.085f,
            BurstCount: 5);

        public static readonly ModuleSpec PointDefenseFlak = new(
            Id: "pd_flak",
            Name: "Flak Point-Defense",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: false,
            ThermalMass: 6f,
            Conductivity: 10f,
            OptimalTemp: 65f,
            PlateauWidth: 80f,
            MinTemp: 0f,
            MaxTemp: 165f,
            HeatOutput: 30f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 11f,
            WeaponRange: 175f,
            FireCooldown: 0.24f,
            ProjectileSpeed: 340f,
            SpreadRad: 0.045f,
            BurstCount: 3,
            IsWideArc: true,
            MinPitchDeg: -10f,
            MaxPitchDeg: 85f);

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
            HeatOutput: 230f,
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
            HeatOutput: 55f,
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
            HeatOutput: 105f,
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
            CoolingPower: 54f,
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

        // ---------------- IMPERIAL TOURIST HIGH-END MODULES (6) ----------------

        public static readonly ModuleSpec GildedLance = new(
            Id: "gilded_lance",
            Name: "Gilded Thermal Lance",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 2,
            IsImperial: true,
            ThermalMass: 11f,
            Conductivity: 14f,
            OptimalTemp: 95f,
            PlateauWidth: 95f,
            MinTemp: 0f,
            MaxTemp: 230f,
            HeatOutput: 82f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 88f,
            WeaponRange: 310f,
            FireCooldown: 0.60f,
            ProjectileSpeed: 400f,
            SpreadRad: 0.002f,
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
            HeatOutput: 84f,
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

        public static readonly ModuleSpec ImperialAegisPd = new(
            Id: "aegis_pd",
            Name: "Aegis Imperial PD",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: true,
            ThermalMass: 8f,
            Conductivity: 16f,
            OptimalTemp: 90f,
            PlateauWidth: 90f,
            MinTemp: 0f,
            MaxTemp: 215f,
            HeatOutput: 32f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 16f,
            WeaponRange: 215f,
            FireCooldown: 0.16f,
            ProjectileSpeed: 420f,
            SpreadRad: 0.015f,
            BurstCount: 2,
            IsWideArc: true,
            MinPitchDeg: -10f,
            MaxPitchDeg: 85f);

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
            CoolingPower: 140f,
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
            HeatOutput: 130f,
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

        public static readonly ModuleSpec TourbillonVuvuzela = new(
            Id: "vuvuzela",
            Name: "Tourbillon Vuvuzela",
            Kind: HardpointKind.Weapon,
            Width: 1,
            Height: 1,
            IsImperial: true,
            ThermalMass: 10f,
            Conductivity: 15f,
            OptimalTemp: 90f,
            PlateauWidth: 110f,
            MinTemp: 0f,
            MaxTemp: 240f,
            HeatOutput: 11f,
            CoolingPower: 0f,
            ThrustBonus: 0f,
            TurnBonus: 0f,
            ArmorBonus: 0f,
            WeaponDamage: 10f,
            WeaponRange: 48f,
            FireCooldown: 0.09f,
            ProjectileSpeed: 120f,
            SpreadRad: 0.14f,
            BurstCount: 3,
            IsWideArc: true,
            MinPitchDeg: -15f,
            MaxPitchDeg: 65f);

        public static readonly IReadOnlyList<ModuleSpec> HumanModules = new[]
        {
            Mg762, Autocannon, Flak, PointDefenseFlak, Recoilless, DieselCore, TurboCore, CopperRad, WeldedPlate
        };

        public static readonly IReadOnlyList<ModuleSpec> ImperialModules = new[]
        {
            GildedLance, TouringPlasma, ImperialAegisPd, GoldRadiator, NobleCore, GildedPlate
        };

        public static readonly IReadOnlyList<ModuleSpec> AllModules = new[]
        {
            Mg762, Autocannon, Flak, PointDefenseFlak, Recoilless, DieselCore, TurboCore, CopperRad, WeldedPlate,
            GildedLance, TouringPlasma, ImperialAegisPd, GoldRadiator, NobleCore, GildedPlate,
            TourbillonVuvuzela
        };

        public static readonly IReadOnlyDictionary<string, ModuleSpec> ModulesById =
            AllModules.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        public static bool TryGetModule(string? id, out ModuleSpec spec)
        {
            if (string.IsNullOrEmpty(id))
            {
                spec = null!;
                return false;
            }
            if (ModulesById.TryGetValue(id, out spec!))
            {
                return true;
            }
            if (ProceduralWeaponGenerator.TryParseId(id, out var key))
            {
                spec = ProceduralWeaponGenerator.Generate(key).Module;
                return true;
            }
            spec = null!;
            return false;
        }

        public static ChassisGrid CreateStarterBuggy()
        {
            var grid = new ChassisGrid(Jackal);
            grid.TryMount(Mg762, "hp.weapon.roof");
            grid.TryMount(DieselCore, "hp.engine.rear");
            grid.TryMount(CopperRad, "hp.radiator.rear");
            WeaponGroupRules.GenerateWeaponGroups(grid);
            return grid;
        }

        public static int GetChassisUpgradeScore(ChassisSpec spec) => spec.Id.ToLowerInvariant() switch
        {
            "jackal" => 0,
            "hornet" => 1,
            "ferret" => 2,
            "kestrel" => 3,
            "mule" => 4,
            "condor" => 5,
            "raptor" => 6,
            "spectre" => 7,
            "manticore" => 8,
            "ironclad" => 9,
            "breaker" => 10,
            "mammoth" => 11,
            "paladin" => 12,
            "bastion" => 13,
            "anvil" => 14,
            _ => 0
        };

        public static ChassisGrid CreateWithDefaultLoadout(ChassisSpec spec)
        {
            var grid = new ChassisGrid(spec);
            if (_packagesById.TryGetValue(spec.Id, out var pkg))
            {
                foreach (var kvp in pkg.DefaultLoadout)
                {
                    if (ModulesById.TryGetValue(kvp.Value, out var mod))
                    {
                        grid.TryMount(mod, kvp.Key);
                    }
                }
            }
            WeaponGroupRules.GenerateWeaponGroups(grid);
            return grid;
        }
    }
}
