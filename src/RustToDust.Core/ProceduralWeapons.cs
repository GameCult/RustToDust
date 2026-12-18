using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using MessagePack;

namespace RustToDust.Core
{
    [MessagePackObject]
    public readonly record struct ProceduralWeaponKey(
        [property: Key(0)] ulong Seed,
        [property: Key(1)] byte Manufacturer,
        [property: Key(2)] byte Archetype,
        [property: Key(3)] byte Tier,
        [property: Key(4)] byte Flags);

    public readonly record struct ModularWeaponAssembly(
        byte ReceiverIdx,
        byte BarrelIdx,
        byte FeedIdx,
        byte MuzzleIdx,
        ManufacturerId Palette,
        float VisualScale,
        bool IsWideArc)
    {
        public string ReceiverPartName => ProceduralWeaponParts.ReceiverNames[ReceiverIdx & 3];
        public string BarrelPartName => ProceduralWeaponParts.BarrelNames[BarrelIdx & 3];
        public string FeedPartName => ProceduralWeaponParts.FeedNames[FeedIdx & 3];
        public string MuzzlePartName => ProceduralWeaponParts.MuzzleNames[MuzzleIdx & 3];
    }

    public static class ProceduralWeaponParts
    {
        public static readonly string[] ReceiverNames =
        {
            "rx_salvage_frame",
            "rx_korrathi_cradle",
            "rx_auralian_prism",
            "rx_vex_pod_rack"
        };

        public static readonly string[] BarrelNames =
        {
            "brl_autocannon",
            "brl_sabot_rail",
            "brl_prism_lance",
            "brl_missile_tube"
        };

        public static readonly string[] FeedNames =
        {
            "fd_belt_drum",
            "fd_rotary_loader",
            "fd_capacitor_bank",
            "fd_swarm_magazine"
        };

        public static readonly string[] MuzzleNames =
        {
            "mz_slotted_brake",
            "mz_mirv_warhead",
            "mz_loiter_aero_fin",
            "mz_plasma_diffuser"
        };
    }

    public sealed class ProceduralWeaponSpec
    {
        public required ProceduralWeaponKey Key { get; init; }
        public required ManufacturerId Manufacturer { get; init; }
        public required WeaponArchetypeKind Archetype { get; init; }
        public required byte WaveTier { get; init; }
        public required string DisplayName { get; init; }
        public required string ManufacturerLabel { get; init; }
        public required string SummaryLine1 { get; init; }
        public required string SummaryLine2 { get; init; }
        public required WeaponVisualClass VisualClass { get; init; }
        public required OrdnanceAudioClass AudioClass { get; init; }
        public required ModularWeaponAssembly Assembly { get; init; }
        public required OrdnanceNodeDef RootNode { get; init; }
        public required OrdnanceNodeDef[] FlattenedNodes { get; init; }
        public required float PowerScore { get; init; }
        public required float RecoilMultiplier { get; init; }
        public required ModuleSpec Module { get; init; }
    }

    public static class ProceduralWeaponGenerator
    {
        private const int MaxCacheEntries = 2048;
        private static readonly ConcurrentDictionary<ProceduralWeaponKey, ProceduralWeaponSpec> _cache = new();

        private static readonly string[] MfgCodes = { "SCR", "KOR", "AUR", "VEX", "THL" };

        private static readonly string[] MfgLabels =
        {
            "Scrap-Frontier Armament",
            "Korrathi Ironworks",
            "Auralian Optics",
            "Vex-Nine Collective",
            "Thalassan Forge"
        };

        private static readonly string[][] PrefixPools =
        {
            new[] { "Rustbucket", "Gutter", "Jury-Rigged", "Wrenchborn", "Scrapyard" },
            new[] { "Korrathi", "Bastion-Breaker", "Slag-Hammer", "Ironjaw", "Redline" },
            new[] { "Auralian", "Sol-7", "Sun-Glass", "Helios", "Prism-Born" },
            new[] { "Vex-Nine", "Bramble", "Hive-Mind", "Neuro-Weave", "Widowmaker" },
            new[] { "Thalassan", "Abyssal", "Voltaic", "Tide-Breaker", "Deep-Arc" }
        };

        private static readonly string[] TierTags = { "Mk-I", "Mk-II", "Mk-III", "Apex" };

        private static readonly uint[] MfgColors =
        {
            0xFFAA33FFu, // ScrapFrontier amber
            0xF2C422FFu, // Korrathi hazard yellow/orange
            0x38E8FFFFu, // Auralian cyan-gold
            0x7CF230FFu, // Vex-Nine violet-lime
            0x2CB8FFFFu  // Thalassan electric blue
        };

        public static string FormatId(ProceduralWeaponKey key)
        {
            int mfg = Math.Clamp((int)key.Manufacturer, 0, MfgCodes.Length - 1);
            int arch = Math.Clamp((int)key.Archetype, 0, 19);
            int tier = key.Tier & 0xF;
            int flags = key.Flags & 0xF;
            return $"proc:{MfgCodes[mfg]}:{arch:X2}:{tier:X1}{flags:X1}:{key.Seed:X16}";
        }

        public static bool TryParseId(string? id, out ProceduralWeaponKey key)
        {
            key = default;
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("proc:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] parts = id.Split(':');
            if (parts.Length != 5)
            {
                return false;
            }

            int mfgIdx = -1;
            for (int i = 0; i < MfgCodes.Length; i++)
            {
                if (string.Equals(parts[1], MfgCodes[i], StringComparison.OrdinalIgnoreCase))
                {
                    mfgIdx = i;
                    break;
                }
            }
            if (mfgIdx < 0)
            {
                return false;
            }

            if (!byte.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte arch) || arch >= 20)
            {
                return false;
            }

            if (parts[3].Length != 2 ||
                !byte.TryParse(parts[3].AsSpan(0, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte tier) ||
                !byte.TryParse(parts[3].AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte flags))
            {
                return false;
            }

            if (!ulong.TryParse(parts[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong seed))
            {
                return false;
            }

            key = new ProceduralWeaponKey(seed, (byte)mfgIdx, arch, tier, flags);
            return true;
        }

        public static ProceduralWeaponSpec CreateDreamSabotSled(ulong seed = 0x5AB0700010001UL, byte tier = 2) =>
            Generate(new ProceduralWeaponKey(seed, (byte)ManufacturerId.KorrathiIronworks, (byte)WeaponArchetypeKind.SabotRocketSled, tier, 1));

        public static ProceduralWeaponSpec CreateDreamLoiteringDrone(ulong seed = 0xD204E00020002UL, byte tier = 3) =>
            Generate(new ProceduralWeaponKey(seed, (byte)ManufacturerId.AuralianOptics, (byte)WeaponArchetypeKind.LoiteringLaserDrone, tier, 1));

        public static ProceduralWeaponSpec CreateDreamMirvMineBlanket(ulong seed = 0xB1A4E00030003UL, byte tier = 2) =>
            Generate(new ProceduralWeaponKey(seed, (byte)ManufacturerId.KorrathiIronworks, (byte)WeaponArchetypeKind.MirvMineBlanket, tier, 1));

        public static ProceduralWeaponSpec CreateDreamWeapon(WeaponArchetypeKind archetype, ulong seed = 0xCAFE00001UL, byte tier = 2)
        {
            byte mfg = (byte)((int)archetype / 4);
            return Generate(new ProceduralWeaponKey(seed, mfg, (byte)archetype, tier, 1));
        }

        public static ProceduralWeaponSpec RollForWave(int wave, ulong matchSeed, int ordinal)
        {
            ulong h = Mix64(matchSeed ^ ((ulong)(uint)wave * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)ordinal * 0xBF58476D1CE4E5B9UL));
            int clampedWave = Math.Clamp(wave, 0, 3);
            ManufacturerId mfg = clampedWave switch
            {
                0 => ManufacturerId.ScrapFrontier,
                1 => (h % 3) switch
                {
                    0 => ManufacturerId.ScrapFrontier,
                    1 => ManufacturerId.KorrathiIronworks,
                    _ => ManufacturerId.VexNineCollective
                },
                2 => (h % 3) switch
                {
                    0 => ManufacturerId.KorrathiIronworks,
                    1 => ManufacturerId.VexNineCollective,
                    _ => ManufacturerId.AuralianOptics
                },
                _ => (h % 4) switch
                {
                    0 => ManufacturerId.KorrathiIronworks,
                    1 => ManufacturerId.AuralianOptics,
                    2 => ManufacturerId.VexNineCollective,
                    _ => ManufacturerId.ThalassanForge
                }
            };

            byte arch = (byte)((int)mfg * 4 + (int)((h >> 8) & 3));
            return Generate(new ProceduralWeaponKey(h, (byte)mfg, arch, (byte)clampedWave, 0));
        }

        public static ProceduralWeaponSpec RollForManufacturer(ManufacturerId mfg, int tier, ulong seed)
        {
            ulong h = Mix64(seed ^ ((ulong)(byte)mfg * 0x94D049BB133111EBUL));
            byte arch = (byte)((int)mfg * 4 + (int)((h >> 6) & 3));
            byte clampedTier = (byte)Math.Clamp(tier, 0, 3);
            return Generate(new ProceduralWeaponKey(h, (byte)mfg, arch, clampedTier, 0));
        }

        public static ProceduralWeaponSpec Generate(ProceduralWeaponKey key)
        {
            var normalized = NormalizeKey(key);
            if (_cache.TryGetValue(normalized, out var existing))
            {
                return existing;
            }

            if (_cache.Count >= MaxCacheEntries)
            {
                _cache.Clear();
            }

            var built = BuildSpec(normalized);
            _cache[normalized] = built;
            return built;
        }

        private static ProceduralWeaponKey NormalizeKey(ProceduralWeaponKey key)
        {
            byte mfg = (byte)Math.Clamp((int)key.Manufacturer, 0, 4);
            byte arch = (byte)Math.Clamp((int)key.Archetype, 0, 19);
            byte tier = (byte)(key.Tier & 3);
            byte flags = (byte)(key.Flags & 0xF);
            return new ProceduralWeaponKey(key.Seed, mfg, arch, tier, flags);
        }

        private static ProceduralWeaponSpec BuildSpec(ProceduralWeaponKey key)
        {
            var mfg = (ManufacturerId)key.Manufacturer;
            var arch = (WeaponArchetypeKind)key.Archetype;
            byte tier = key.Tier;
            bool isCanonicalDream = (key.Flags & 1) != 0;

            ulong rng = Mix64(key.Seed ^ ((ulong)key.Manufacturer << 48) ^ ((ulong)key.Archetype << 32) ^ ((ulong)tier << 16) ^ key.Flags);

            var (rx, brl, fd, mz) = SelectModularParts(mfg, arch, isCanonicalDream, ref rng);
            float tierScale = 1f + tier * 0.14f;
            float rollDmg = isCanonicalDream ? 1f : Lerp(0.92f, 1.12f, NextFloat(ref rng));
            float rollCd = isCanonicalDream ? 1f : Lerp(0.92f, 1.08f, NextFloat(ref rng));
            float rollHeat = isCanonicalDream ? 1f : Lerp(0.92f, 1.08f, NextFloat(ref rng));

            // Receiver modifiers
            float rxDmgMult = rx switch { 1 => 1.32f, _ => 1.0f };
            float rxCdMult = rx switch { 1 => 1.25f, _ => 1.0f };
            float rxHeatMult = rx switch { 0 => 0.88f, 1 => 1.30f, _ => 1.0f };
            float rxSpreadMult = rx switch { 2 => 0.45f, _ => 1.0f };
            float rxRangeMult = rx switch { 2 => 1.20f, _ => 1.0f };
            int rxBurstAdd = rx == 3 ? 1 : 0;
            float rxThermalMassAdd = rx == 0 ? 5f : 0f;
            float rxRecoilMult = rx switch { 0 => 1.15f, 2 => 0f, _ => 1.0f };

            // Barrel modifiers
            float brlVelMult = brl == 0 ? 1.25f : 1.0f;
            float brlCdMult = brl == 0 ? 0.85f : 1.0f;
            float brlEnergyMult = brl == 2 ? 1.25f : 1.0f;

            // Feed modifiers
            float fdHeatMult = fd switch { 0 => 0.85f, 1 => 1.28f, 2 => 1.22f, _ => 1.0f };
            float fdCdMult = fd switch { 0 => 0.90f, 1 => 0.68f, _ => 1.0f };
            float fdSpreadAdd = fd == 1 ? 0.012f : 0f;
            float fdEnergyMult = fd == 2 ? 1.28f : 1.0f;
            float fdThermalMassAdd = fd == 2 ? 4f : 0f;
            int fdSplitAdd = fd == 3 ? 3 : 0;

            // Muzzle modifiers
            float mzSpreadMult = mz == 0 ? 0.70f : 1.0f;
            float mzRecoilMult = mz == 0 ? 0.80f : 1.0f;

            float mfgRecoil = mfg switch
            {
                ManufacturerId.ScrapFrontier => 1.20f,
                ManufacturerId.KorrathiIronworks => 1.45f,
                ManufacturerId.AuralianOptics => 0.0f,
                ManufacturerId.VexNineCollective => 0.75f,
                _ => 0.55f
            };
            float recoilMult = mfgRecoil * rxRecoilMult * mzRecoilMult;

            string prefix = PrefixPools[(int)mfg][(int)(NextU64(ref rng) % (ulong)PrefixPools[(int)mfg].Length)];
            string tierTag = TierTags[tier & 3];
            uint colorRgba = MfgColors[(int)mfg];

            bool isWideArc = arch == WeaponArchetypeKind.PointDefenseWeb;
            var assembly = new ModularWeaponAssembly(rx, brl, fd, mz, mfg, VisualScale: 1.0f, IsWideArc: isWideArc);

            var buildCtx = new ArchetypeBuildContext
            {
                Mfg = mfg,
                Arch = arch,
                Tier = tier,
                TierScale = tierScale,
                RollDmg = rollDmg,
                RollCd = rollCd,
                RollHeat = rollHeat,
                RxDmgMult = rxDmgMult,
                RxCdMult = rxCdMult,
                RxHeatMult = rxHeatMult,
                RxSpreadMult = rxSpreadMult,
                RxRangeMult = rxRangeMult,
                RxBurstAdd = rxBurstAdd,
                RxThermalMassAdd = rxThermalMassAdd,
                BrlVelMult = brlVelMult,
                BrlCdMult = brlCdMult,
                BrlEnergyMult = brlEnergyMult,
                FdHeatMult = fdHeatMult,
                FdCdMult = fdCdMult,
                FdSpreadAdd = fdSpreadAdd,
                FdEnergyMult = fdEnergyMult,
                FdThermalMassAdd = fdThermalMassAdd,
                FdSplitAdd = fdSplitAdd,
                MzSpreadMult = mzSpreadMult,
                BarrelIdx = brl,
                MuzzleIdx = mz,
                ColorRgba = colorRgba,
                Prefix = prefix,
                TierTag = tierTag,
                IsCanonicalDream = isCanonicalDream
            };

            var built = BuildArchetype(buildCtx);
            var flattened = OrdnanceGraphValidator.ValidateAndFlatten(built.Root);

            float powerScore = ComputePowerScore(built.Root, built.BurstCount, built.Cooldown, built.DirectSummaryDmg, isWideArc);
            string id = FormatId(key);
            bool isImperial = mfg != ManufacturerId.ScrapFrontier;

            var modSpec = new ModuleSpec(
                Id: id,
                Name: built.DisplayName,
                Kind: HardpointKind.Weapon,
                Width: 1,
                Height: built.Height,
                IsImperial: isImperial,
                ThermalMass: MathF.Max(5f, built.ThermalMass),
                Conductivity: built.Conductivity,
                OptimalTemp: built.OptimalTemp,
                PlateauWidth: built.PlateauWidth,
                MinTemp: 0f,
                MaxTemp: built.MaxTemp,
                HeatOutput: MathF.Max(8f, built.HeatOutput),
                CoolingPower: 0f,
                ThrustBonus: 0f,
                TurnBonus: 0f,
                ArmorBonus: 0f,
                WeaponDamage: built.DirectSummaryDmg,
                WeaponRange: built.Range,
                FireCooldown: MathF.Max(0.10f, built.Cooldown),
                ProjectileSpeed: built.DisplaySpeed,
                SpreadRad: MathF.Max(0.001f, built.SpreadRad),
                BurstCount: Math.Max(1, built.BurstCount),
                IsWideArc: isWideArc,
                MinPitchDeg: isWideArc ? -10f : -15f,
                MaxPitchDeg: isWideArc ? 85f : 45f,
                VisualClassOverride: built.VisualClass,
                EffectivePowerScore: powerScore);

            var spec = new ProceduralWeaponSpec
            {
                Key = key,
                Manufacturer = mfg,
                Archetype = arch,
                WaveTier = tier,
                DisplayName = built.DisplayName,
                ManufacturerLabel = MfgLabels[(int)mfg],
                SummaryLine1 = built.SummaryLine1,
                SummaryLine2 = built.SummaryLine2,
                VisualClass = built.VisualClass,
                AudioClass = built.AudioClass,
                Assembly = assembly,
                RootNode = built.Root,
                FlattenedNodes = flattened,
                PowerScore = powerScore,
                RecoilMultiplier = recoilMult,
                Module = modSpec with { Procedural = null } // temporary placeholder replaced below
            };

            var finalModule = modSpec with { Procedural = spec };
            return new ProceduralWeaponSpec
            {
                Key = spec.Key,
                Manufacturer = spec.Manufacturer,
                Archetype = spec.Archetype,
                WaveTier = spec.WaveTier,
                DisplayName = spec.DisplayName,
                ManufacturerLabel = spec.ManufacturerLabel,
                SummaryLine1 = spec.SummaryLine1,
                SummaryLine2 = spec.SummaryLine2,
                VisualClass = spec.VisualClass,
                AudioClass = spec.AudioClass,
                Assembly = spec.Assembly,
                RootNode = spec.RootNode,
                FlattenedNodes = spec.FlattenedNodes,
                PowerScore = spec.PowerScore,
                RecoilMultiplier = spec.RecoilMultiplier,
                Module = finalModule
            };
        }

        private static (byte Rx, byte Brl, byte Fd, byte Mz) SelectModularParts(
            ManufacturerId mfg,
            WeaponArchetypeKind arch,
            bool isCanonicalDream,
            ref ulong rng)
        {
            if (isCanonicalDream)
            {
                return arch switch
                {
                    WeaponArchetypeKind.SabotRocketSled => (1, 1, 0, 0),
                    WeaponArchetypeKind.LoiteringLaserDrone => (2, 3, 2, 2),
                    WeaponArchetypeKind.MirvMineBlanket => (3, 3, 3, 1),
                    _ => ((byte)mfg switch { 0 => (byte)0, 1 => (byte)1, 2 => (byte)2, 3 => (byte)3, _ => (byte)2 },
                          (byte)((int)arch & 3),
                          (byte)(((int)arch + 1) & 3),
                          (byte)(((int)arch + 2) & 3))
                };
            }

            byte rx = arch switch
            {
                WeaponArchetypeKind.SabotRocketSled => 1,
                WeaponArchetypeKind.LoiteringLaserDrone => 2,
                WeaponArchetypeKind.MirvMineBlanket => (NextU64(ref rng) & 1) == 0 ? (byte)3 : (byte)1,
                _ => (byte)(NextU64(ref rng) % 4)
            };
            byte brl = arch switch
            {
                WeaponArchetypeKind.SabotRocketSled or WeaponArchetypeKind.HypervelocityGaussRail => 1,
                WeaponArchetypeKind.LoiteringLaserDrone or WeaponArchetypeKind.MirvMineBlanket or WeaponArchetypeKind.HomingSwarmPod => 3,
                WeaponArchetypeKind.RefractingPrismLance or WeaponArchetypeKind.RailPlasmaBeam => 2,
                _ => (byte)(NextU64(ref rng) % 4)
            };
            byte fd = arch switch
            {
                WeaponArchetypeKind.MirvMineBlanket or WeaponArchetypeKind.HomingSwarmPod or WeaponArchetypeKind.AirburstProximitySwarm => 3,
                WeaponArchetypeKind.LoiteringLaserDrone or WeaponArchetypeKind.ArcDischargeLance or WeaponArchetypeKind.PlasmaPoolMortar => 2,
                _ => (byte)(NextU64(ref rng) % 4)
            };
            byte mz = arch switch
            {
                WeaponArchetypeKind.MirvMineBlanket or WeaponArchetypeKind.ClusterSiegeMortar or WeaponArchetypeKind.AirburstProximitySwarm => 1,
                WeaponArchetypeKind.LoiteringLaserDrone => 2,
                WeaponArchetypeKind.PlasmaPoolMortar or WeaponArchetypeKind.ArcDischargeLance or WeaponArchetypeKind.ThermalOverloadOrb => 3,
                _ => (byte)(NextU64(ref rng) % 4)
            };

            return (rx, brl, fd, mz);
        }

        private sealed class ArchetypeBuildContext
        {
            public ManufacturerId Mfg;
            public WeaponArchetypeKind Arch;
            public byte Tier;
            public float TierScale;
            public float RollDmg;
            public float RollCd;
            public float RollHeat;
            public float RxDmgMult;
            public float RxCdMult;
            public float RxHeatMult;
            public float RxSpreadMult;
            public float RxRangeMult;
            public int RxBurstAdd;
            public float RxThermalMassAdd;
            public float BrlVelMult;
            public float BrlCdMult;
            public float BrlEnergyMult;
            public float FdHeatMult;
            public float FdCdMult;
            public float FdSpreadAdd;
            public float FdEnergyMult;
            public float FdThermalMassAdd;
            public int FdSplitAdd;
            public float MzSpreadMult;
            public byte BarrelIdx;
            public byte MuzzleIdx;
            public uint ColorRgba;
            public string Prefix = "";
            public string TierTag = "";
            public bool IsCanonicalDream;
        }

        private sealed class BuiltArchetype
        {
            public string DisplayName = "";
            public string SummaryLine1 = "";
            public string SummaryLine2 = "";
            public WeaponVisualClass VisualClass;
            public OrdnanceAudioClass AudioClass;
            public OrdnanceNodeDef Root = null!;
            public int Height = 1;
            public float ThermalMass = 10f;
            public float Conductivity = 12f;
            public float OptimalTemp = 75f;
            public float PlateauWidth = 75f;
            public float MaxTemp = 190f;
            public float HeatOutput = 60f;
            public float DirectSummaryDmg = 30f;
            public float Range = 220f;
            public float Cooldown = 0.5f;
            public float DisplaySpeed = 240f;
            public float SpreadRad = 0.02f;
            public int BurstCount = 1;
        }

        private static BuiltArchetype BuildArchetype(ArchetypeBuildContext c)
        {
            float baseDmgScale = c.TierScale * c.RollDmg * c.RxDmgMult;
            float energyDmgScale = baseDmgScale * c.BrlEnergyMult * c.FdEnergyMult;
            float cdScale = c.RollCd * c.RxCdMult * c.BrlCdMult * c.FdCdMult;
            float heatScale = c.RollHeat * c.RxHeatMult * c.FdHeatMult;
            float spreadScale = c.RxSpreadMult * c.MzSpreadMult;
            float velScale = c.BrlVelMult;

            switch (c.Arch)
            {
                // ---- SCRAP-FRONTIER (0..3) ----
                case WeaponArchetypeKind.RotaryAutocannon:
                {
                    float dmg = 14f * baseDmgScale;
                    int burst = Math.Clamp(3 + c.RxBurstAdd, 1, 5);
                    float range = 200f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 260f * velScale,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 4f,
                        VisualClass = WeaponVisualClass.Autocannon,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.09f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Rotary Autocannon {c.TierTag}",
                        SummaryLine1 = $"SCR ROTARY | {dmg:F0}x{burst} DMG | {range:F0}m | 1x2",
                        SummaryLine2 = "Spin-up twin-drum autocannon shreds exposed hull cells",
                        VisualClass = WeaponVisualClass.Autocannon,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        Root = root,
                        Height = 2,
                        ThermalMass = 9f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 9f,
                        OptimalTemp = 70f,
                        PlateauWidth = 85f,
                        MaxTemp = 175f,
                        HeatOutput = 62f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.30f * cdScale,
                        DisplaySpeed = 260f * velScale,
                        SpreadRad = (0.032f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                case WeaponArchetypeKind.FlakBurstCannon:
                {
                    float dmg = 11f * baseDmgScale;
                    float splash = 9f * baseDmgScale;
                    int burst = Math.Clamp(4 + c.RxBurstAdd, 1, 6);
                    float range = 135f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 210f * velScale,
                        Range = range,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 3.2f,
                        CraterRadius = 1.6f,
                        CraterDepth = 0.25f,
                        CraterFirstBurstOnly = true,
                        IsAirburst = true,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.11f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Flak Scatter-Rig {c.TierTag}",
                        SummaryLine1 = $"SCR FLAK | {dmg:F0}x{burst} AIRBURST | {range:F0}m | 1x1",
                        SummaryLine2 = "Proximity-timed shrapnel clouds scour light armor & rotors",
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        Root = root,
                        Height = 1,
                        ThermalMass = 7f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 9f,
                        OptimalTemp = 68f,
                        PlateauWidth = 80f,
                        MaxTemp = 170f,
                        HeatOutput = 68f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.56f * cdScale,
                        DisplaySpeed = 210f * velScale,
                        SpreadRad = (0.11f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                case WeaponArchetypeKind.SabotSlugCannon:
                {
                    float dmg = 64f * baseDmgScale;
                    float speed = 340f * velScale;
                    float range = 270f * c.RxRangeMult;
                    byte pen = (byte)(c.BarrelIdx == 1 ? 2 : 1);
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = speed,
                        GravityScale = 0.12f,
                        MaxLifetime = 1.4f,
                        Range = range,
                        DirectDamage = dmg,
                        MaxPenetrations = pen,
                        PenetrationDamageDecay = 0.72f,
                        CraterRadius = 1.8f,
                        CraterDepth = 0.35f,
                        VisualClass = WeaponVisualClass.Autocannon,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.12f,
                        VisualShape = OrdnanceVisualShape.SabotCarrier,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 1.4f, Action = OrdnanceTriggerAction.Fizzle }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Sabot Slug-Cannon {c.TierTag}",
                        SummaryLine1 = $"SCR SABOT | {dmg:F0} AP | {speed:F0}m/s | 1x2",
                        SummaryLine2 = $"High-velocity tungsten slug punches {pen + 1} hull layers",
                        VisualClass = WeaponVisualClass.Autocannon,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        Root = root,
                        Height = 2,
                        ThermalMass = 12f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 10f,
                        OptimalTemp = 72f,
                        PlateauWidth = 85f,
                        MaxTemp = 185f,
                        HeatOutput = 88f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 1.05f * cdScale,
                        DisplaySpeed = speed,
                        SpreadRad = (0.012f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.DumbRocketPod:
                {
                    float dmg = 34f * baseDmgScale;
                    float splash = 26f * baseDmgScale;
                    int burst = Math.Clamp(2 + c.RxBurstAdd, 1, 4);
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        InitialSpeed = 75f * velScale,
                        ThrustAccel = 145f,
                        BurnTime = 1.2f,
                        MaxSpeed = 220f * velScale,
                        MaxLifetime = 2.6f,
                        Range = 250f * c.RxRangeMult,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 4.6f,
                        CraterRadius = 2.6f,
                        CraterDepth = 0.55f,
                        ScorchRadius = 3.2f,
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.6f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Rocket Salvo Pod {c.TierTag}",
                        SummaryLine1 = $"SCR ROCKET | {dmg + splash:F0}x{burst} HE | 220m/s | 1x2",
                        SummaryLine2 = "Unguided booster salvo saturates ridge lines with HE blast",
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 11f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 9f,
                        OptimalTemp = 70f,
                        PlateauWidth = 85f,
                        MaxTemp = 180f,
                        HeatOutput = 76f * heatScale,
                        DirectSummaryDmg = dmg + splash * 0.5f,
                        Range = 250f * c.RxRangeMult,
                        Cooldown = 1.15f * cdScale,
                        DisplaySpeed = 220f * velScale,
                        SpreadRad = (0.045f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                // ---- KORRATHI IRONWORKS (4..7) ----
                case WeaponArchetypeKind.SabotRocketSled:
                {
                    float s0Dmg = (c.IsCanonicalDream ? 42f : 38f * baseDmgScale);
                    float s1Direct = (c.IsCanonicalDream ? 74f : 68f * baseDmgScale);
                    float s1Splash = (c.IsCanonicalDream ? 48f : 44f * baseDmgScale);
                    float s0Speed = c.IsCanonicalDream ? 240f : 230f * velScale;
                    float s1MaxSpeed = c.IsCanonicalDream ? 360f : 350f * velScale;
                    float range = 340f * c.RxRangeMult;

                    var stage1 = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        InitialSpeed = 200f,
                        ThrustAccel = 260f,
                        BurnTime = 1.4f,
                        MaxSpeed = s1MaxSpeed,
                        MaxLifetime = 2.6f,
                        Range = range,
                        DirectDamage = s1Direct,
                        SplashDamage = s1Splash,
                        SplashRadius = 5.5f,
                        HeatTransfer = 28f,
                        CraterRadius = 4.2f,
                        CraterDepth = 1.0f,
                        ScorchRadius = 4.6f,
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.6f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = s0Speed,
                        GravityScale = 0.18f,
                        MaxLifetime = 2.0f,
                        Range = range,
                        DirectDamage = s0Dmg,
                        SplashDamage = 12f,
                        SplashRadius = 2.4f,
                        CraterRadius = 1.8f,
                        CraterDepth = 0.4f,
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.SabotCarrier,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule
                            {
                                Kind = OrdnanceTriggerKind.StageElapsed,
                                Threshold = 0.18f,
                                Action = OrdnanceTriggerAction.Transition,
                                ChildNode = stage1,
                                EjectSabotVfx = true
                            },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    return new BuiltArchetype
                    {
                        DisplayName = c.IsCanonicalDream ? $"Korrathi {c.TierTag} Sabot-Rocket Sled" : $"{c.Prefix} Sabot-Rocket Sled {c.TierTag}",
                        SummaryLine1 = $"KOR SABOT SLED | {s1Direct:F0}+{s1Splash:F0} AP | {s1MaxSpeed:F0}m/s | 1x2",
                        SummaryLine2 = "2-stage sabot sled: sheds booster at 0.18s into 360m/s AP warhead",
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 16f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 11f,
                        OptimalTemp = 78f,
                        PlateauWidth = 80f,
                        MaxTemp = 195f,
                        HeatOutput = (c.IsCanonicalDream ? 120f : 115f * heatScale),
                        DirectSummaryDmg = s1Direct + s1Splash,
                        Range = range,
                        Cooldown = (c.IsCanonicalDream ? 1.25f : 1.25f * cdScale),
                        DisplaySpeed = s1MaxSpeed,
                        SpreadRad = (c.IsCanonicalDream ? 0.008f : (0.010f + c.FdSpreadAdd) * spreadScale),
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.MirvMineBlanket:
                {
                    int splitCount = c.IsCanonicalDream ? 10 : Math.Clamp(8 + c.FdSplitAdd, 6, 12);
                    float mineSplash = c.IsCanonicalDream ? 34f : 30f * baseDmgScale;
                    float range = 220f * c.RxRangeMult;

                    var mineStage = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.StationaryMine,
                        InitialSpeed = 0f,
                        ArmDelay = 0.6f,
                        ProximityRadius = 6.5f,
                        ProximityIgnoreOwner = true,
                        MaxLifetime = 28f,
                        InterceptHp = 15f,
                        SplashDamage = mineSplash,
                        SplashRadius = 6.5f,
                        HeatTransfer = 18f,
                        CraterRadius = 2.2f,
                        CraterDepth = 0.45f,
                        ScorchRadius = 2.8f,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Mine,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Proximity, Threshold = 6.5f, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 28f, Action = OrdnanceTriggerAction.Fizzle }
                        }
                    };

                    var bombletStage = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = 26f,
                        GravityScale = 1.2f,
                        MaxLifetime = 5.0f,
                        DirectDamage = 12f,
                        SplashDamage = 18f,
                        SplashRadius = 3.5f,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Mine,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = mineStage },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 5.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        LaunchPitchBiasDeg = 26f,
                        InitialSpeed = 72f,
                        GravityScale = 1.25f,
                        MaxLifetime = 4.5f,
                        Range = range,
                        DirectDamage = 25f,
                        SplashDamage = 24f,
                        SplashRadius = 4.5f,
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule
                            {
                                Kind = OrdnanceTriggerKind.Apex,
                                MinAge = 0.25f,
                                Action = OrdnanceTriggerAction.Split,
                                ChildNode = bombletStage,
                                SplitCount = splitCount,
                                SplitConeDeg = 48f
                            },
                            new OrdnanceTriggerRule
                            {
                                Kind = OrdnanceTriggerKind.Impact,
                                Action = OrdnanceTriggerAction.Split,
                                ChildNode = bombletStage,
                                SplitCount = Math.Min(6, splitCount),
                                SplitConeDeg = 60f
                            },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 4.5f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    return new BuiltArchetype
                    {
                        DisplayName = c.IsCanonicalDream ? $"Korrathi {c.TierTag} MIRV Mine-Blanket" : $"{c.Prefix} MIRV Mine-Blanket {c.TierTag}",
                        SummaryLine1 = $"KOR MIRV MINES | {splitCount}x{mineSplash:F0} PROX | {range:F0}m | 1x2",
                        SummaryLine2 = $"Carrier splits at apex into {splitCount} ground-armed proximity mines",
                        VisualClass = WeaponVisualClass.RocketSalvo,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 14f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 10f,
                        OptimalTemp = 76f,
                        PlateauWidth = 80f,
                        MaxTemp = 190f,
                        HeatOutput = (c.IsCanonicalDream ? 105f : 105f * heatScale),
                        DirectSummaryDmg = mineSplash * splitCount * 0.35f,
                        Range = range,
                        Cooldown = (c.IsCanonicalDream ? 1.55f : 1.55f * cdScale),
                        DisplaySpeed = 72f,
                        SpreadRad = (c.IsCanonicalDream ? 0.015f : (0.018f + c.FdSpreadAdd) * spreadScale),
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.ClusterSiegeMortar:
                {
                    int splitCount = Math.Clamp(6 + c.FdSplitAdd, 4, 10);
                    float subSplash = 28f * baseDmgScale;
                    float range = 260f * c.RxRangeMult;
                    var sub = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = 34f,
                        GravityScale = 1.35f,
                        MaxLifetime = 4.0f,
                        DirectDamage = 22f * baseDmgScale,
                        SplashDamage = subSplash,
                        SplashRadius = 5.2f,
                        CraterRadius = 2.8f,
                        CraterDepth = 0.65f,
                        ScorchRadius = 3.2f,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 4.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        LaunchPitchBiasDeg = 34f,
                        InitialSpeed = 80f,
                        GravityScale = 1.25f,
                        MaxLifetime = 4.5f,
                        Range = range,
                        DirectDamage = 35f * baseDmgScale,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Apex, MinAge = 0.30f, Action = OrdnanceTriggerAction.Split, ChildNode = sub, SplitCount = splitCount, SplitConeDeg = 40f },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Cluster Siege Mortar {c.TierTag}",
                        SummaryLine1 = $"KOR MORTAR | {splitCount}x{subSplash:F0} HE | {range:F0}m | 1x2",
                        SummaryLine2 = "High-arc siege shell bursts over cover into HE bomblets",
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.CannonHeavy,
                        Root = root,
                        Height = 2,
                        ThermalMass = 15f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 10f,
                        OptimalTemp = 78f,
                        PlateauWidth = 80f,
                        MaxTemp = 195f,
                        HeatOutput = 110f * heatScale,
                        DirectSummaryDmg = subSplash * 3.0f,
                        Range = range,
                        Cooldown = 1.65f * cdScale,
                        DisplaySpeed = 80f,
                        SpreadRad = (0.024f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.GyrojetBunkerBuster:
                {
                    float dmg = 92f * baseDmgScale;
                    float splash = 58f * baseDmgScale;
                    float range = 290f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        InitialSpeed = 110f * velScale,
                        ThrustAccel = 190f,
                        BurnTime = 1.5f,
                        MaxSpeed = 290f * velScale,
                        MaxLifetime = 2.8f,
                        Range = range,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 7.0f,
                        HeatTransfer = 35f,
                        CraterRadius = 4.8f,
                        CraterDepth = 1.2f,
                        ScorchRadius = 5.4f,
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.8f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Gyrojet Bunker-Buster {c.TierTag}",
                        SummaryLine1 = $"KOR GYROJET | {dmg:F0}+{splash:F0} HE | 290m/s | 1x2",
                        SummaryLine2 = "Heavy bunker-buster warhead excavates 4.8m craters on impact",
                        VisualClass = WeaponVisualClass.Explosive,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 16f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 11f,
                        OptimalTemp = 78f,
                        PlateauWidth = 80f,
                        MaxTemp = 195f,
                        HeatOutput = 135f * heatScale,
                        DirectSummaryDmg = dmg + splash,
                        Range = range,
                        Cooldown = 1.50f * cdScale,
                        DisplaySpeed = 290f * velScale,
                        SpreadRad = (0.015f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = 1
                    };
                }

                // ---- AURALIAN OPTICS (8..11) ----
                case WeaponArchetypeKind.LoiteringLaserDrone:
                {
                    const float loiterDuration = 4.5f;
                    float beamDmg = c.IsCanonicalDream ? 18f : 16f * energyDmgScale;
                    float diveDmg = c.IsCanonicalDream ? 65f : 58f * baseDmgScale;
                    float diveSplash = c.IsCanonicalDream ? 45f : 40f * baseDmgScale;
                    float range = 260f * c.RxRangeMult;

                    var laserBeam = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 400f,
                        Range = 130f,
                        DirectDamage = beamDmg,
                        HeatTransfer = 18f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.16f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };

                    var diveBomb = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HomingMissile,
                        InitialSpeed = 48f,
                        ThrustAccel = 95f,
                        BurnTime = 2.5f,
                        MaxSpeed = 115f,
                        TurnRateRad = 5.2f,
                        SeekerConeDeg = 135f,
                        SeekerRange = 160f,
                        MaxLifetime = 2.5f,
                        DirectDamage = diveDmg,
                        SplashDamage = diveSplash,
                        SplashRadius = 6.0f,
                        HeatTransfer = 26f,
                        CraterRadius = 3.2f,
                        CraterDepth = 0.7f,
                        ScorchRadius = 3.8f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Drone,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.5f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    var loiterStage = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.LoiterOrbit,
                        LoiterAltitudeAgl = 35f,
                        LoiterOrbitRadius = 15f,
                        LoiterOrbitSpeedRad = 1.45f,
                        MaxLifetime = loiterDuration,
                        InterceptHp = 35f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Drone,
                        WhileAlive = new OrdnanceWhileAliveDef
                        {
                            Interval = 0.45f,
                            MaxPulses = 9,
                            TriggerScanRadius = 110f,
                            RequireHostileTarget = true,
                            TargetConeDeg = 75f,
                            ChildNode = laserBeam
                        },
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule
                            {
                                Kind = OrdnanceTriggerKind.Timeout,
                                Threshold = loiterDuration,
                                Action = OrdnanceTriggerAction.Transition,
                                ChildNode = diveBomb
                            }
                        }
                    };

                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        LaunchPitchBiasDeg = 40f,
                        InitialSpeed = 52f,
                        ThrustAccel = 60f,
                        BurnTime = 1.0f,
                        MaxSpeed = 95f,
                        MaxLifetime = 2.0f,
                        Range = range,
                        DirectDamage = 40f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Drone,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule
                            {
                                Kind = OrdnanceTriggerKind.StageElapsed,
                                Threshold = 1.1f,
                                Action = OrdnanceTriggerAction.Transition,
                                ChildNode = loiterStage
                            },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };

                    return new BuiltArchetype
                    {
                        DisplayName = c.IsCanonicalDream ? $"Auralian {c.TierTag} Loitering Prism-Drone" : $"{c.Prefix} Loitering Prism-Drone {c.TierTag}",
                        SummaryLine1 = $"AUR DRONE | 9x{beamDmg:F0} LASER + {diveDmg:F0} DIVE | 1x1",
                        SummaryLine2 = "Orbits at 35m AGL pulsing downward lasers, then dive-bombs on expiry",
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        Root = root,
                        Height = 1,
                        ThermalMass = 12f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 14f,
                        OptimalTemp = 90f,
                        PlateauWidth = 80f,
                        MaxTemp = 215f,
                        HeatOutput = (c.IsCanonicalDream ? 95f : 95f * heatScale),
                        DirectSummaryDmg = beamDmg * 5f + diveDmg,
                        Range = range,
                        Cooldown = c.IsCanonicalDream ? loiterDuration * 1.5f : loiterDuration + (loiterDuration * 0.5f * cdScale),
                        DisplaySpeed = 95f,
                        SpreadRad = (c.IsCanonicalDream ? 0.005f : (0.008f + c.FdSpreadAdd) * spreadScale),
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.RefractingPrismLance:
                {
                    float dmg = 58f * energyDmgScale;
                    float range = 310f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 450f,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 34f,
                        MaxPenetrations = 1,
                        PenetrationDamageDecay = 0.65f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.16f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Refracting Prism-Lance {c.TierTag}",
                        SummaryLine1 = $"AUR LANCE | {dmg:F0} THERM PIERCE | {range:F0}m | 1x2",
                        SummaryLine2 = "Zero-recoil coherent prism beam pierces and superheats targets",
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        Root = root,
                        Height = 2,
                        ThermalMass = 11f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 14f,
                        OptimalTemp = 92f,
                        PlateauWidth = 80f,
                        MaxTemp = 215f,
                        HeatOutput = 98f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.62f * cdScale,
                        DisplaySpeed = 450f,
                        SpreadRad = 0.003f * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.PulsedBeamSweeper:
                {
                    float dmg = 18f * energyDmgScale;
                    int burst = Math.Clamp(2 + c.RxBurstAdd, 1, 4);
                    float range = 230f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 400f,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 14f,
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.12f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Pulsed Beam Sweeper {c.TierTag}",
                        SummaryLine1 = $"AUR SWEEPER | {dmg:F0}x{burst} LASER | {range:F0}m | 1x1",
                        SummaryLine2 = "Rapid-cycle optical emitter paints enemy radiators with thermal shear",
                        VisualClass = WeaponVisualClass.ThermalBeam,
                        AudioClass = OrdnanceAudioClass.LaserHeavy,
                        Root = root,
                        Height = 1,
                        ThermalMass = 9f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 15f,
                        OptimalTemp = 90f,
                        PlateauWidth = 85f,
                        MaxTemp = 210f,
                        HeatOutput = 66f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.24f * cdScale,
                        DisplaySpeed = 400f,
                        SpreadRad = 0.008f * spreadScale,
                        BurstCount = burst
                    };
                }

                case WeaponArchetypeKind.ThermalOverloadOrb:
                {
                    float dmg = 38f * energyDmgScale;
                    float splash = 32f * energyDmgScale;
                    float range = 240f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = 95f * velScale,
                        GravityScale = 0.08f,
                        MaxLifetime = 3.2f,
                        Range = range,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 6.0f,
                        HeatTransfer = 65f,
                        ScorchRadius = 4.0f,
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Pool,
                        WhileAlive = new OrdnanceWhileAliveDef
                        {
                            Interval = 0.25f,
                            MaxPulses = 12,
                            RadialHeat = 12f,
                            RadialDamage = 4f,
                            RadialRadius = 8.0f
                        },
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 3.2f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Thermal Overload Orb {c.TierTag}",
                        SummaryLine1 = $"AUR ORB | {dmg + splash:F0} + HEAT RADIATION | 95m/s | 1x1",
                        SummaryLine2 = "Slow incandescent star-orb cooks nearby rigs in flight & spikes on hit",
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        Root = root,
                        Height = 1,
                        ThermalMass = 11f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 14f,
                        OptimalTemp = 92f,
                        PlateauWidth = 80f,
                        MaxTemp = 215f,
                        HeatOutput = 105f * heatScale,
                        DirectSummaryDmg = dmg + splash,
                        Range = range,
                        Cooldown = 1.05f * cdScale,
                        DisplaySpeed = 95f * velScale,
                        SpreadRad = 0.008f * spreadScale,
                        BurstCount = 1
                    };
                }

                // ---- VEX-NINE COLLECTIVE (12..15) ----
                case WeaponArchetypeKind.HomingSwarmPod:
                {
                    float dmg = 15f * baseDmgScale;
                    float splash = 10f * baseDmgScale;
                    int burst = Math.Clamp(3 + c.RxBurstAdd, 2, 5);
                    float range = 270f * c.RxRangeMult;
                    var terminalHoming = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HomingMissile,
                        InitialSpeed = 48f * velScale,
                        ThrustAccel = 140f,
                        BurnTime = 2.0f,
                        MaxSpeed = 165f * velScale,
                        TurnRateRad = 2.3f,
                        SeekerConeDeg = 50f,
                        SeekerRange = MathF.Min(165f, range),
                        InterceptHp = 10f,
                        MaxLifetime = 2.6f,
                        Range = range,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 3.2f,
                        CraterRadius = 2.0f,
                        CraterDepth = 0.35f,
                        ScorchRadius = 2.5f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.6f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        LaunchPitchBiasDeg = 20f,
                        InitialSpeed = 52f * velScale,
                        ThrustAccel = 45f,
                        BurnTime = 0.35f,
                        GravityScale = 0.65f,
                        MaxSpeed = 72f * velScale,
                        InterceptHp = 10f,
                        MaxLifetime = 0.85f,
                        Range = range,
                        DirectDamage = dmg,
                        SplashDamage = splash,
                        SplashRadius = 3.2f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 0.85f, Action = OrdnanceTriggerAction.Transition, ChildNode = terminalHoming }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Homing Swarm Pod {c.TierTag}",
                        SummaryLine1 = $"VEX SWARM | {dmg + splash:F0}x{burst} SEEKER | 165m/s | 1x2",
                        SummaryLine2 = "Boosts above cover, pauses to acquire, then dives into visible hulls",
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 12f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 12f,
                        OptimalTemp = 80f,
                        PlateauWidth = 85f,
                        MaxTemp = 195f,
                        HeatOutput = 96f * heatScale,
                        DirectSummaryDmg = dmg + splash * 0.5f,
                        Range = range,
                        Cooldown = 2.45f * cdScale,
                        DisplaySpeed = 165f * velScale,
                        SpreadRad = (0.065f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                case WeaponArchetypeKind.AirburstProximitySwarm:
                {
                    int splitCount = Math.Clamp(5 + c.FdSplitAdd, 4, 9);
                    float dartDmg = 20f * baseDmgScale;
                    float range = 270f * c.RxRangeMult;
                    var dart = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HomingMissile,
                        InitialSpeed = 85f,
                        ThrustAccel = 110f,
                        BurnTime = 1.4f,
                        MaxSpeed = 175f,
                        TurnRateRad = 5.4f,
                        SeekerConeDeg = 125f,
                        SeekerRange = 90f,
                        MaxLifetime = 2.0f,
                        DirectDamage = dartDmg,
                        SplashDamage = 14f * baseDmgScale,
                        SplashRadius = 3.4f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.RocketBoosted,
                        InitialSpeed = 95f * velScale,
                        ThrustAccel = 140f,
                        BurnTime = 1.2f,
                        MaxSpeed = 210f * velScale,
                        ProximityRadius = 15f,
                        ProximityIgnoreOwner = true,
                        MaxLifetime = 2.5f,
                        Range = range,
                        DirectDamage = 28f * baseDmgScale,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Rocket,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Proximity, Threshold = 15f, MinAge = 0.15f, Action = OrdnanceTriggerAction.Split, ChildNode = dart, SplitCount = splitCount, SplitConeDeg = 55f },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 2.5f, Action = OrdnanceTriggerAction.Split, ChildNode = dart, SplitCount = splitCount, SplitConeDeg = 55f }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Proximity Swarm Carrier {c.TierTag}",
                        SummaryLine1 = $"VEX AIRBURST | {splitCount}x{dartDmg:F0} DARTS | {range:F0}m | 1x2",
                        SummaryLine2 = $"Fuses 15m short of target to scatter {splitCount} homing micro-darts",
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 2,
                        ThermalMass = 12f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 12f,
                        OptimalTemp = 80f,
                        PlateauWidth = 85f,
                        MaxTemp = 195f,
                        HeatOutput = 88f * heatScale,
                        DirectSummaryDmg = dartDmg * splitCount * 0.55f,
                        Range = range,
                        Cooldown = 1.30f * cdScale,
                        DisplaySpeed = 210f * velScale,
                        SpreadRad = (0.020f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.SmartSpiderMineTrap:
                {
                    float mineDmg = 36f * baseDmgScale;
                    int burst = Math.Clamp(3 + c.RxBurstAdd, 2, 4);
                    float range = 175f * c.RxRangeMult;
                    var mine = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.StationaryMine,
                        ArmDelay = 0.5f,
                        ProximityRadius = 6.0f,
                        ProximityIgnoreOwner = true,
                        MaxLifetime = 26f,
                        InterceptHp = 16f,
                        SplashDamage = mineDmg,
                        SplashRadius = 6.0f,
                        HeatTransfer = 16f,
                        CraterRadius = 2.0f,
                        CraterDepth = 0.4f,
                        ScorchRadius = 2.6f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Mine,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Proximity, Threshold = 6.0f, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 26f, Action = OrdnanceTriggerAction.Fizzle }
                        }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        LaunchPitchBiasDeg = 18f,
                        InitialSpeed = 58f,
                        GravityScale = 1.15f,
                        MaxLifetime = 4.0f,
                        Range = range,
                        DirectDamage = 14f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Mine,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = mine },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 4.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Spider-Mine Trap {c.TierTag}",
                        SummaryLine1 = $"VEX MINES | {burst}x{mineDmg:F0} SMART TRAP | {range:F0}m | 1x1",
                        SummaryLine2 = "Deploys IFF-safe spider mines that ignore owner & ambush pursuers",
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.RocketSalvo,
                        Root = root,
                        Height = 1,
                        ThermalMass = 10f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 12f,
                        OptimalTemp = 80f,
                        PlateauWidth = 85f,
                        MaxTemp = 195f,
                        HeatOutput = 72f * heatScale,
                        DirectSummaryDmg = mineDmg,
                        Range = range,
                        Cooldown = 1.20f * cdScale,
                        DisplaySpeed = 58f,
                        SpreadRad = (0.09f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                case WeaponArchetypeKind.PointDefenseWeb:
                {
                    float dmg = 6.5f * energyDmgScale;
                    int burst = Math.Clamp(3 + c.RxBurstAdd, 2, 4);
                    float range = 185f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 420f * velScale,
                        Range = range,
                        DirectDamage = dmg,
                        IsAirburst = true,
                        HeatTransfer = 2.5f,
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.CannonLight,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.09f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Aegis PD-Web {c.TierTag}",
                        SummaryLine1 = $"VEX WIDE-PD | {dmg:F0}x{burst} +85deg AUTO | {range:F0}m | 1x1",
                        SummaryLine2 = "Wide-arc automated interceptor web tracks VTOLs & loitering drones",
                        VisualClass = WeaponVisualClass.SwarmSmart,
                        AudioClass = OrdnanceAudioClass.CannonLight,
                        Root = root,
                        Height = 1,
                        ThermalMass = 9f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 15f,
                        OptimalTemp = 85f,
                        PlateauWidth = 90f,
                        MaxTemp = 210f,
                        HeatOutput = 38f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.24f * cdScale,
                        DisplaySpeed = 420f * velScale,
                        SpreadRad = (0.032f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = burst
                    };
                }

                // ---- THALASSAN FORGE (16..19) ----
                case WeaponArchetypeKind.HypervelocityGaussRail:
                {
                    float dmg = 96f * baseDmgScale;
                    float speed = 420f * velScale;
                    float range = 380f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = speed,
                        GravityScale = 0.02f,
                        MaxLifetime = 1.2f,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 18f,
                        MaxPenetrations = 2,
                        PenetrationDamageDecay = 0.75f,
                        CraterRadius = 2.4f,
                        CraterDepth = 0.45f,
                        ScorchRadius = 2.8f,
                        VisualClass = WeaponVisualClass.GaussRail,
                        AudioClass = OrdnanceAudioClass.GaussRail,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.15f,
                        VisualShape = OrdnanceVisualShape.SabotCarrier,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 1.2f, Action = OrdnanceTriggerAction.Fizzle }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Gauss Rail-Driver {c.TierTag}",
                        SummaryLine1 = $"THL GAUSS | {dmg:F0}x3 PIERCE | {speed:F0}m/s | 1x2",
                        SummaryLine2 = "420m/s electromagnetic slug over-penetrates through 2 armored hulls",
                        VisualClass = WeaponVisualClass.GaussRail,
                        AudioClass = OrdnanceAudioClass.GaussRail,
                        Root = root,
                        Height = 2,
                        ThermalMass = 14f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 14f,
                        OptimalTemp = 92f,
                        PlateauWidth = 70f,
                        MaxTemp = 210f,
                        HeatOutput = 135f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 1.35f * cdScale,
                        DisplaySpeed = speed,
                        SpreadRad = 0.004f * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.PlasmaPoolMortar:
                {
                    float impactSplash = 36f * energyDmgScale;
                    float poolTickDmg = 12f * energyDmgScale;
                    float range = 240f * c.RxRangeMult;
                    var pool = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.StationaryMine,
                        ArmDelay = 0f,
                        IsThermalPool = true,
                        MaxLifetime = 6.0f,
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Pool,
                        WhileAlive = new OrdnanceWhileAliveDef
                        {
                            Interval = 0.5f,
                            MaxPulses = 12,
                            RadialDamage = poolTickDmg,
                            RadialHeat = 22f,
                            RadialRadius = 6.5f
                        },
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 6.0f, Action = OrdnanceTriggerAction.Fizzle } }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        LaunchPitchBiasDeg = 22f,
                        InitialSpeed = 82f * velScale,
                        GravityScale = 1.1f,
                        MaxLifetime = 4.0f,
                        Range = range,
                        DirectDamage = 28f * energyDmgScale,
                        SplashDamage = impactSplash,
                        SplashRadius = 5.5f,
                        HeatTransfer = 35f,
                        ScorchRadius = 6.2f,
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        ColorRgba = c.ColorRgba,
                        VisualShape = OrdnanceVisualShape.Pool,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Transition, ChildNode = pool },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 4.0f, Action = OrdnanceTriggerAction.Detonate }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Plasma Pool Mortar {c.TierTag}",
                        SummaryLine1 = $"THL PLASMA | {impactSplash:F0} + 6s SCORCH POOL | 1x2",
                        SummaryLine2 = "Ignites a 6.5m scorching plasma puddle roasting chassis treads",
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        Root = root,
                        Height = 2,
                        ThermalMass = 13f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 14f,
                        OptimalTemp = 95f,
                        PlateauWidth = 75f,
                        MaxTemp = 215f,
                        HeatOutput = 115f * heatScale,
                        DirectSummaryDmg = impactSplash + poolTickDmg * 4f,
                        Range = range,
                        Cooldown = 1.35f * cdScale,
                        DisplaySpeed = 82f * velScale,
                        SpreadRad = (0.016f + c.FdSpreadAdd) * spreadScale,
                        BurstCount = 1
                    };
                }

                case WeaponArchetypeKind.ArcDischargeLance:
                {
                    float dmg = 42f * energyDmgScale;
                    float arcDmg = 18f * energyDmgScale;
                    float range = 250f * c.RxRangeMult;
                    var arcBolt = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.Ballistic,
                        InitialSpeed = 180f,
                        GravityScale = 0f,
                        MaxLifetime = 0.22f,
                        DirectDamage = arcDmg,
                        HeatTransfer = 18f,
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.12f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate },
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Timeout, Threshold = 0.22f, Action = OrdnanceTriggerAction.Fizzle }
                        }
                    };
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 420f,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 28f,
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.14f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[]
                        {
                            new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Split, ChildNode = arcBolt, SplitCount = 3, SplitConeDeg = 75f }
                        }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Arc Discharge Lance {c.TierTag}",
                        SummaryLine1 = $"THL ARC | {dmg:F0} + 3x{arcDmg:F0} CHAIN | {range:F0}m | 1x2",
                        SummaryLine2 = "Primary lightning beam forks 3 secondary plasma arcs off hit surface",
                        VisualClass = WeaponVisualClass.PlasmaPpc,
                        AudioClass = OrdnanceAudioClass.PlasmaPpc,
                        Root = root,
                        Height = 2,
                        ThermalMass = 12f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 15f,
                        OptimalTemp = 92f,
                        PlateauWidth = 75f,
                        MaxTemp = 215f,
                        HeatOutput = 92f * heatScale,
                        DirectSummaryDmg = dmg + arcDmg * 1.5f,
                        Range = range,
                        Cooldown = 0.72f * cdScale,
                        DisplaySpeed = 420f,
                        SpreadRad = 0.008f * spreadScale,
                        BurstCount = 1
                    };
                }

                default: // RailPlasmaBeam
                {
                    float dmg = 68f * energyDmgScale;
                    float range = 320f * c.RxRangeMult;
                    var root = new OrdnanceNodeDef
                    {
                        Motion = OrdnanceMotion.HitscanBeam,
                        InitialSpeed = 460f,
                        Range = range,
                        DirectDamage = dmg,
                        HeatTransfer = 44f,
                        MaxPenetrations = 2,
                        PenetrationDamageDecay = 0.72f,
                        ScorchRadius = 2.6f,
                        VisualClass = WeaponVisualClass.GaussRail,
                        AudioClass = OrdnanceAudioClass.GaussRail,
                        ColorRgba = c.ColorRgba,
                        TracerTtl = 0.16f,
                        VisualShape = OrdnanceVisualShape.Bolt,
                        Triggers = new[] { new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate } }
                    };
                    return new BuiltArchetype
                    {
                        DisplayName = $"{c.Prefix} Rail-Plasma Beam {c.TierTag}",
                        SummaryLine1 = $"THL RAIL-PPC | {dmg:F0} PIERCE+HEAT | {range:F0}m | 1x2",
                        SummaryLine2 = "Superheated magnetic particle beam punches multiple targets & spikes heat",
                        VisualClass = WeaponVisualClass.GaussRail,
                        AudioClass = OrdnanceAudioClass.GaussRail,
                        Root = root,
                        Height = 2,
                        ThermalMass = 14f + c.RxThermalMassAdd + c.FdThermalMassAdd,
                        Conductivity = 15f,
                        OptimalTemp = 95f,
                        PlateauWidth = 70f,
                        MaxTemp = 220f,
                        HeatOutput = 118f * heatScale,
                        DirectSummaryDmg = dmg,
                        Range = range,
                        Cooldown = 0.88f * cdScale,
                        DisplaySpeed = 460f,
                        SpreadRad = 0.004f * spreadScale,
                        BurstCount = 1
                    };
                }
            }
        }

        private static float ComputePowerScore(OrdnanceNodeDef root, int burstCount, float cooldown, float summaryDmg, bool isWideArc = false)
        {
            float effectivePerShot = MathF.Max(summaryDmg, root.DirectDamage + root.SplashDamage * 0.8f);
            float alpha = effectivePerShot * MathF.Max(1, burstCount);
            float dps = alpha / MathF.Max(0.15f, cooldown);
            float baseScore = 0.65f * dps + 0.35f * alpha;
            float complexityBonus = isWideArc ? 0.38f : 1f;
            if (!isWideArc && root.Motion is OrdnanceMotion.RocketBoosted or OrdnanceMotion.HomingMissile or OrdnanceMotion.LoiterOrbit)
            {
                complexityBonus += 0.25f;
            }
            if (!isWideArc && (root.Triggers.Length > 1 || root.WhileAlive is not null || root.MaxPenetrations > 0))
            {
                complexityBonus += 0.35f;
            }
            return baseScore * complexityBonus;
        }

        private static ulong Mix64(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        private static ulong NextU64(ref ulong state)
        {
            state = Mix64(state);
            return state;
        }

        private static float NextFloat(ref ulong state) =>
            (NextU64(ref state) & 0xFFFFFFUL) / (float)0x1000000UL;

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    }
}
