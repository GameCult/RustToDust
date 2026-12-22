using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum ManufacturerId : byte
    {
        ScrapFrontier = 0,
        KorrathiIronworks = 1,
        AuralianOptics = 2,
        VexNineCollective = 3,
        ThalassanForge = 4
    }

    public enum WeaponArchetypeKind : byte
    {
        // ScrapFrontier (0..3)
        RotaryAutocannon = 0,
        FlakBurstCannon = 1,
        SabotSlugCannon = 2,
        DumbRocketPod = 3,

        // KorrathiIronworks (4..7)
        SabotRocketSled = 4,
        MirvMineBlanket = 5,
        ClusterSiegeMortar = 6,
        GyrojetBunkerBuster = 7,

        // AuralianOptics (8..11)
        LoiteringLaserDrone = 8,
        RefractingPrismLance = 9,
        PulsedBeamSweeper = 10,
        ThermalOverloadOrb = 11,

        // VexNineCollective (12..15)
        HomingSwarmPod = 12,
        AirburstProximitySwarm = 13,
        SmartSpiderMineTrap = 14,
        PointDefenseWeb = 15,

        // ThalassanForge (16..19)
        HypervelocityGaussRail = 16,
        PlasmaPoolMortar = 17,
        ArcDischargeLance = 18,
        RailPlasmaBeam = 19
    }

    public enum OrdnanceAudioClass : byte
    {
        CannonLight = 0,
        CannonHeavy = 1,
        RocketSalvo = 2,
        LaserHeavy = 3,
        GaussRail = 4,
        PlasmaPpc = 5
    }

    public enum OrdnanceMotion : byte
    {
        HitscanBeam = 0,
        Ballistic = 1,
        RocketBoosted = 2,
        HomingMissile = 3,
        LoiterOrbit = 4,
        StationaryMine = 5
    }

    public enum OrdnanceTriggerKind : byte
    {
        Impact = 0,
        Timeout = 1,
        Altitude = 2,
        Proximity = 3,
        StageElapsed = 4,
        Apex = 5
    }

    public enum OrdnanceTriggerAction : byte
    {
        Detonate = 0,
        Split = 1,
        Transition = 2,
        Fizzle = 3
    }

    public enum OrdnanceVisualShape : byte
    {
        None = 0,
        Bolt = 1,
        Rocket = 2,
        SabotCarrier = 3,
        Drone = 4,
        Mine = 5,
        Pool = 6
    }

    public sealed class OrdnanceTriggerRule
    {
        public OrdnanceTriggerKind Kind { get; init; }
        public float Threshold { get; init; }
        public float MinAge { get; init; }
        public OrdnanceTriggerAction Action { get; init; }
        public OrdnanceNodeDef? ChildNode { get; init; }
        public int SplitCount { get; init; } = 1;
        public float SplitConeDeg { get; init; } = 30f;
        public bool EjectSabotVfx { get; init; }
    }

    public sealed class OrdnanceWhileAliveDef
    {
        public float Interval { get; init; } = 0.5f;
        public int MaxPulses { get; init; } = 8;
        public float TriggerScanRadius { get; init; } = 95f;
        public bool RequireHostileTarget { get; init; } = true;
        public float TargetConeDeg { get; init; } = 75f;
        public OrdnanceNodeDef? ChildNode { get; init; }
        public float RadialHeat { get; init; }
        public float RadialDamage { get; init; }
        public float RadialRadius { get; init; }
    }

    public sealed class OrdnanceNodeDef
    {
        public const int MaxAllowedDepth = 4;
        public const int MaxShotSubSpawnBudget = 16;

        public byte DefIndex { get; internal set; }
        public byte Depth { get; internal set; }

        public OrdnanceMotion Motion { get; init; } = OrdnanceMotion.HitscanBeam;
        public float InitialSpeed { get; init; } = 220f;
        public float LaunchPitchBiasDeg { get; init; }
        public float GravityScale { get; init; } = 1f;
        public float ThrustAccel { get; init; }
        public float BurnTime { get; init; }
        public float MaxSpeed { get; init; }
        public float TurnRateRad { get; init; }
        public float SeekerConeDeg { get; init; } = 60f;
        public float SeekerRange { get; init; } = 220f;
        public float LoiterAltitudeAgl { get; init; } = 35f;
        public float LoiterOrbitRadius { get; init; } = 15f;
        public float LoiterOrbitSpeedRad { get; init; } = 1.45f;
        public float ArmDelay { get; init; }
        public float ProximityRadius { get; init; }
        public bool ProximityIgnoreOwner { get; init; } = true;
        public bool IsThermalPool { get; init; }
        public float InterceptHp { get; init; }
        public float MaxLifetime { get; init; } = 5f;
        public float Range { get; init; } = 200f;

        public float DirectDamage { get; init; }
        public float SplashDamage { get; init; }
        public float SplashRadius { get; init; }
        public float HeatTransfer { get; init; }
        public float CraterRadius { get; init; }
        public float CraterDepth { get; init; }
        public float ScorchRadius { get; init; }
        public bool CraterFirstBurstOnly { get; init; }
        public byte MaxPenetrations { get; init; }
        public float PenetrationDamageDecay { get; init; } = 0.72f;
        public bool IsAirburst { get; init; }

        public OrdnanceWhileAliveDef? WhileAlive { get; init; }
        public OrdnanceTriggerRule[] Triggers { get; init; } = Array.Empty<OrdnanceTriggerRule>();

        public WeaponVisualClass VisualClass { get; init; } = WeaponVisualClass.KineticLight;
        public OrdnanceAudioClass AudioClass { get; init; } = OrdnanceAudioClass.CannonLight;
        public uint ColorRgba { get; init; } = 0xFFE888FFu;
        public float TracerTtl { get; init; } = 0.10f;
        public OrdnanceVisualShape VisualShape { get; init; } = OrdnanceVisualShape.Bolt;
    }

    public static class OrdnanceGraphValidator
    {
        public static OrdnanceNodeDef[] ValidateAndFlatten(OrdnanceNodeDef root)
        {
            ArgumentNullException.ThrowIfNull(root);

            var activeStack = new HashSet<OrdnanceNodeDef>(ReferenceEqualityComparer.Instance);
            var visited = new List<OrdnanceNodeDef>(8);
            var visitedSet = new Dictionary<OrdnanceNodeDef, byte>(ReferenceEqualityComparer.Instance);

            int peakConcurrent = ValidateNode(root, depth: 0, activeStack, visited, visitedSet);
            if (peakConcurrent > OrdnanceNodeDef.MaxShotSubSpawnBudget)
            {
                throw new InvalidOperationException(
                    $"OrdnanceNodeDef sub-spawn budget {peakConcurrent} exceeds MaxShotSubSpawnBudget {OrdnanceNodeDef.MaxShotSubSpawnBudget}.");
            }

            if (visited.Count > 32)
            {
                throw new InvalidOperationException($"OrdnanceNodeDef tree exceeds 32 flattened nodes (got {visited.Count}).");
            }

            for (int i = 0; i < visited.Count; i++)
            {
                visited[i].DefIndex = (byte)i;
                visited[i].Depth = visitedSet[visited[i]];
            }

            return visited.ToArray();
        }

        private static int ValidateNode(
            OrdnanceNodeDef node,
            int depth,
            HashSet<OrdnanceNodeDef> activeStack,
            List<OrdnanceNodeDef> visited,
            Dictionary<OrdnanceNodeDef, byte> visitedSet)
        {
            if (depth >= OrdnanceNodeDef.MaxAllowedDepth)
            {
                throw new InvalidOperationException(
                    $"OrdnanceNodeDef depth {depth} violates MaxAllowedDepth ({OrdnanceNodeDef.MaxAllowedDepth}, valid 0..{OrdnanceNodeDef.MaxAllowedDepth - 1}).");
            }

            if (!activeStack.Add(node))
            {
                throw new InvalidOperationException("Cyclic OrdnanceNodeDef graph detected.");
            }

            ValidateFiniteFields(node);

            if (!visitedSet.TryGetValue(node, out byte prevDepth))
            {
                visitedSet[node] = (byte)depth;
                visited.Add(node);
            }
            else if (depth > prevDepth)
            {
                visitedSet[node] = (byte)depth;
            }

            int whileAliveSubSpawns = 0;
            int maxTriggerSubSpawns = 0;
            const long BudgetCapSentinel = OrdnanceNodeDef.MaxShotSubSpawnBudget + 1L;

            if (node.WhileAlive is { } wa)
            {
                if (!float.IsFinite(wa.Interval) || wa.Interval <= 0f ||
                    !float.IsFinite(wa.TriggerScanRadius) || wa.TriggerScanRadius < 0f ||
                    !float.IsFinite(wa.TargetConeDeg) || wa.TargetConeDeg < 0f ||
                    !float.IsFinite(wa.RadialDamage) || wa.RadialDamage < 0f ||
                    !float.IsFinite(wa.RadialHeat) || wa.RadialHeat < 0f ||
                    !float.IsFinite(wa.RadialRadius) || wa.RadialRadius < 0f ||
                    wa.MaxPulses < 0)
                {
                    throw new InvalidOperationException("OrdnanceWhileAliveDef contains invalid non-finite or negative values.");
                }

                if (wa.ChildNode is not null)
                {
                    int childBudget = ValidateNode(wa.ChildNode, depth + 1, activeStack, visited, visitedSet);
                    if (childBudget > 0)
                    {
                        int pulses = Math.Clamp(wa.MaxPulses, 1, 32);
                        whileAliveSubSpawns = (int)Math.Min(BudgetCapSentinel, (long)pulses * childBudget);
                    }
                }
            }

            if (node.Triggers is not null)
            {
                for (int i = 0; i < node.Triggers.Length; i++)
                {
                    var tr = node.Triggers[i];
                    if (!float.IsFinite(tr.Threshold) || tr.Threshold < 0f ||
                        !float.IsFinite(tr.MinAge) || tr.MinAge < 0f ||
                        !float.IsFinite(tr.SplitConeDeg) || tr.SplitConeDeg < 0f)
                    {
                        throw new InvalidOperationException("OrdnanceTriggerRule contains non-finite or negative values.");
                    }

                    if (tr.Action == OrdnanceTriggerAction.Split)
                    {
                        if (tr.SplitCount < 1 || tr.SplitCount > OrdnanceNodeDef.MaxShotSubSpawnBudget)
                        {
                            throw new InvalidOperationException(
                                $"OrdnanceTriggerRule.SplitCount={tr.SplitCount} must be in [1..{OrdnanceNodeDef.MaxShotSubSpawnBudget}].");
                        }
                        if (tr.ChildNode is null)
                        {
                            throw new InvalidOperationException("Split trigger requires non-null ChildNode.");
                        }
                        int childBudget = ValidateNode(tr.ChildNode, depth + 1, activeStack, visited, visitedSet);
                        long branchBudget = (long)tr.SplitCount * Math.Max(1, childBudget);
                        maxTriggerSubSpawns = Math.Max(maxTriggerSubSpawns, (int)Math.Min(BudgetCapSentinel, branchBudget));
                    }
                    else if (tr.Action == OrdnanceTriggerAction.Transition)
                    {
                        if (tr.ChildNode is null)
                        {
                            throw new InvalidOperationException("Transition trigger requires non-null ChildNode.");
                        }
                        int childBudget = ValidateNode(tr.ChildNode, depth + 1, activeStack, visited, visitedSet);
                        maxTriggerSubSpawns = Math.Max(maxTriggerSubSpawns, (int)Math.Min(BudgetCapSentinel, (long)Math.Max(1, childBudget)));
                    }
                }
            }

            int totalSubSpawns = (int)Math.Min(BudgetCapSentinel, (long)whileAliveSubSpawns + maxTriggerSubSpawns);

            activeStack.Remove(node);
            return node.Motion == OrdnanceMotion.HitscanBeam
                ? totalSubSpawns
                : Math.Max(1, totalSubSpawns);
        }

        private static void ValidateFiniteFields(OrdnanceNodeDef n)
        {
            bool valid =
                float.IsFinite(n.InitialSpeed) && n.InitialSpeed >= 0f &&
                float.IsFinite(n.LaunchPitchBiasDeg) &&
                float.IsFinite(n.GravityScale) &&
                float.IsFinite(n.ThrustAccel) && n.ThrustAccel >= 0f &&
                float.IsFinite(n.BurnTime) && n.BurnTime >= 0f &&
                float.IsFinite(n.MaxSpeed) && n.MaxSpeed >= 0f &&
                float.IsFinite(n.TurnRateRad) && n.TurnRateRad >= 0f &&
                float.IsFinite(n.SeekerConeDeg) &&
                float.IsFinite(n.SeekerRange) && n.SeekerRange >= 0f &&
                float.IsFinite(n.LoiterAltitudeAgl) && n.LoiterAltitudeAgl >= 0f &&
                float.IsFinite(n.LoiterOrbitRadius) && n.LoiterOrbitRadius >= 0f &&
                float.IsFinite(n.LoiterOrbitSpeedRad) &&
                float.IsFinite(n.ArmDelay) && n.ArmDelay >= 0f &&
                float.IsFinite(n.ProximityRadius) && n.ProximityRadius >= 0f &&
                float.IsFinite(n.InterceptHp) && n.InterceptHp >= 0f &&
                float.IsFinite(n.MaxLifetime) && n.MaxLifetime >= 0f &&
                float.IsFinite(n.Range) && n.Range >= 0f &&
                float.IsFinite(n.DirectDamage) && n.DirectDamage >= 0f &&
                float.IsFinite(n.SplashDamage) && n.SplashDamage >= 0f &&
                float.IsFinite(n.SplashRadius) && n.SplashRadius >= 0f &&
                float.IsFinite(n.HeatTransfer) && n.HeatTransfer >= 0f &&
                float.IsFinite(n.CraterRadius) && n.CraterRadius >= 0f &&
                float.IsFinite(n.CraterDepth) && n.CraterDepth >= 0f &&
                float.IsFinite(n.ScorchRadius) && n.ScorchRadius >= 0f &&
                float.IsFinite(n.PenetrationDamageDecay) && n.PenetrationDamageDecay >= 0f &&
                float.IsFinite(n.TracerTtl) && n.TracerTtl >= 0f;

            if (!valid)
            {
                throw new InvalidOperationException("OrdnanceNodeDef contains non-finite or negative scalar field.");
            }
        }
    }

    public static class OrdnanceCatalogMapper
    {
        private static readonly Dictionary<string, OrdnanceNodeDef> _legacyById = new(StringComparer.OrdinalIgnoreCase);

        static OrdnanceCatalogMapper()
        {
            RegisterLegacy(Catalog.Mg762, WeaponVisualClass.KineticLight, OrdnanceAudioClass.CannonLight, 0xFFE888FFu, 0.09f);
            RegisterLegacy(Catalog.Autocannon, WeaponVisualClass.Autocannon, OrdnanceAudioClass.CannonHeavy, 0xFF9933FFu, 0.10f);
            RegisterLegacy(Catalog.Flak, WeaponVisualClass.Explosive, OrdnanceAudioClass.CannonHeavy, 0xFF6622FFu, 0.12f,
                craterRadius: 2.0f, craterDepth: 0.35f, craterFirstBurstOnly: true, isAirburst: true,
                splashDamage: 5.0f, splashRadius: 2.8f);
            RegisterLegacy(Catalog.PointDefenseFlak, WeaponVisualClass.KineticLight, OrdnanceAudioClass.CannonLight, 0xFF8833FFu, 0.09f,
                isAirburst: true);
            RegisterLegacy(Catalog.Recoilless, WeaponVisualClass.Explosive, OrdnanceAudioClass.CannonHeavy, 0xFF6622FFu, 0.12f,
                craterRadius: 4.2f, craterDepth: 1.05f, scorchRadius: 4.5f);
            RegisterLegacy(Catalog.GildedLance, WeaponVisualClass.ThermalBeam, OrdnanceAudioClass.LaserHeavy, 0xFFD966FFu, 0.13f);
            RegisterLegacy(Catalog.TouringPlasma, WeaponVisualClass.ThermalBeam, OrdnanceAudioClass.PlasmaPpc, 0x5CE6FFFFu, 0.13f);
            RegisterLegacy(Catalog.ImperialAegisPd, WeaponVisualClass.ThermalBeam, OrdnanceAudioClass.LaserHeavy, 0x5CE6FFFFu, 0.13f);
            RegisterLegacy(Catalog.TourbillonVuvuzela, WeaponVisualClass.ThermalBeam, OrdnanceAudioClass.PlasmaPpc, 0xFF44D8FFu, 0.18f,
                scorchRadius: 1.2f, splashDamage: 4.5f, splashRadius: 2.6f);
        }

        private static void RegisterLegacy(
            ModuleSpec spec,
            WeaponVisualClass visual,
            OrdnanceAudioClass audio,
            uint colorRgba,
            float tracerTtl,
            float craterRadius = 0f,
            float craterDepth = 0f,
            float scorchRadius = 0f,
            bool craterFirstBurstOnly = false,
            bool isAirburst = false,
            float splashDamage = 0f,
            float splashRadius = 0f)
        {
            var root = BuildHitscanFromSpec(spec, visual, audio, colorRgba, tracerTtl, craterRadius, craterDepth, scorchRadius, craterFirstBurstOnly, isAirburst, splashDamage, splashRadius);
            OrdnanceGraphValidator.ValidateAndFlatten(root);
            _legacyById[spec.Id] = root;
        }

        public static OrdnanceNodeDef ResolveRoot(ModuleSpec spec)
        {
            if (spec.Procedural is { } proc)
            {
                return proc.RootNode;
            }

            if (_legacyById.TryGetValue(spec.Id, out var cached))
            {
                return cached;
            }

            var visual = MatchState.ClassifyWeaponVisual(spec);
            var fallback = BuildHitscanFromSpec(spec, visual, OrdnanceAudioClass.CannonLight, 0xFFE888FFu, 0.10f);
            OrdnanceGraphValidator.ValidateAndFlatten(fallback);
            return fallback;
        }

        private static OrdnanceNodeDef BuildHitscanFromSpec(
            ModuleSpec spec,
            WeaponVisualClass visual,
            OrdnanceAudioClass audio,
            uint colorRgba,
            float tracerTtl,
            float craterRadius = 0f,
            float craterDepth = 0f,
            float scorchRadius = 0f,
            bool craterFirstBurstOnly = false,
            bool isAirburst = false,
            float splashDamage = 0f,
            float splashRadius = 0f)
        {
            return new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.HitscanBeam,
                InitialSpeed = MathF.Max(100f, spec.ProjectileSpeed),
                Range = MathF.Max(5f, spec.WeaponRange),
                DirectDamage = spec.WeaponDamage,
                SplashDamage = splashDamage,
                SplashRadius = splashRadius,
                HeatTransfer = spec.HeatOutput * 0.25f,
                CraterRadius = craterRadius,
                CraterDepth = craterDepth,
                ScorchRadius = scorchRadius,
                CraterFirstBurstOnly = craterFirstBurstOnly,
                IsAirburst = isAirburst,
                VisualClass = visual,
                AudioClass = audio,
                ColorRgba = colorRgba,
                TracerTtl = tracerTtl,
                VisualShape = OrdnanceVisualShape.Bolt,
                Triggers = new[]
                {
                    new OrdnanceTriggerRule
                    {
                        Kind = OrdnanceTriggerKind.Impact,
                        Action = OrdnanceTriggerAction.Detonate
                    }
                }
            };
        }
    }
}
