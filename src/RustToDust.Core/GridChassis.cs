using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum GridPlane
    {
        Dorsal,
        Coronal
    }

    public enum MobilityKind
    {
        Wheeled,
        Tracked,
        Vtol,
        Walker
    }

    public enum HardpointKind
    {
        Weapon,
        Engine,
        Radiator,
        Armor,
        Utility
    }

    public sealed record HardpointSpec(
        string Id,
        HardpointKind Kind,
        int X,
        int Y,
        int Width,
        int Height,
        float ArmorBonus,
        float MinPitchDeg = -15f,
        float MaxPitchDeg = 45f,
        bool IsWideArc = false);

    public sealed record ModuleSpec(
        string Id,
        string Name,
        HardpointKind Kind,
        int Width,
        int Height,
        bool IsImperial,
        float ThermalMass,
        float Conductivity,
        float OptimalTemp,
        float PlateauWidth,
        float MinTemp,
        float MaxTemp,
        float HeatOutput,
        float CoolingPower,
        float ThrustBonus,
        float TurnBonus,
        float ArmorBonus,
        float WeaponDamage,
        float WeaponRange,
        float FireCooldown,
        float ProjectileSpeed,
        float SpreadRad,
        int BurstCount,
        bool IsWideArc = false,
        float MinPitchDeg = -15f,
        float MaxPitchDeg = 45f,
        WeaponVisualClass? VisualClassOverride = null,
        float EffectivePowerScore = 0f,
        ProceduralWeaponSpec? Procedural = null)
    {
        /// <summary>
        /// Exact Aetheria trapezoidal plateau curve:
        /// 0 outside [MinTemp, MaxTemp], 1 on [OptimalTemp - PlateauWidth/2, OptimalTemp + PlateauWidth/2],
        /// linear ramp between bounds and plateau.
        /// </summary>
        public float Performance(float temperature)
        {
            if (temperature <= MinTemp || temperature >= MaxTemp)
            {
                return 0f;
            }

            float halfPlateau = PlateauWidth * 0.5f;
            float lowPlateau = OptimalTemp - halfPlateau;
            float highPlateau = OptimalTemp + halfPlateau;

            if (temperature >= lowPlateau && temperature <= highPlateau)
            {
                return 1f;
            }

            if (temperature < lowPlateau)
            {
                float span = MathF.Max(1e-5f, lowPlateau - MinTemp);
                return Math.Clamp((temperature - MinTemp) / span, 0f, 1f);
            }

            float upperSpan = MathF.Max(1e-5f, MaxTemp - highPlateau);
            return Math.Clamp((MaxTemp - temperature) / upperSpan, 0f, 1f);
        }
    }

    public sealed record ChassisSpec(
        string Id,
        string Name,
        GridPlane Plane,
        int Width,
        int Height,
        bool[] Mask,
        HardpointSpec[] Hardpoints,
        float HullConductivity,
        float BaseCellThermalMass,
        float BaseCellArmor,
        float MassKg,
        float BaseThrust,
        float BaseTurnRate,
        float MaxSpeed,
        float HalfWidth,
        float HalfHeight,
        float HalfLength,
        int CargoCapacity,
        MobilityKind Mobility = MobilityKind.Wheeled,
        float HoverMaxAltitudeM = 0f,
        string VehicleClass = "")
    {
        public bool IsWalker =>
            Mobility == MobilityKind.Walker ||
            Plane == GridPlane.Coronal ||
            WalkerGeometrySpec.TryGetForChassis(Id, out _);

        public bool IsVtol => Mobility == MobilityKind.Vtol;

        public bool IsActive(int x, int y) =>
            x >= 0 && x < Width && y >= 0 && y < Height && Mask[y * Width + x];
    }

    public sealed class MountedModule
    {
        private byte _fireGroupMask = WeaponGroupRules.DefaultGroupMask;

        public MountedModule(ModuleSpec spec, string hardpointId, float initialTemp, byte fireGroupMask = WeaponGroupRules.DefaultGroupMask)
        {
            Spec = spec;
            HardpointId = hardpointId;
            CurrentTemp = initialTemp;
            CurrentPerformance = spec.Performance(initialTemp);
            FireGroupMask = fireGroupMask;
        }

        public ModuleSpec Spec { get; }
        public string HardpointId { get; }
        public float Cooldown { get; set; }
        public float CurrentTemp { get; set; }
        public float CurrentPerformance { get; set; }
        public byte FireGroupMask
        {
            get => _fireGroupMask;
            set => _fireGroupMask = WeaponGroupRules.SanitizeGroupMask(value);
        }
    }

    public readonly record struct HitResult(
        int CellX,
        int CellY,
        float ArmorDamage,
        float CoreDamage,
        bool CoreDestroyed);

    public sealed class ChassisGrid
    {
        public const float AmbientTemp = 20f;
        public const float RadiationExponent = 1.6f;
        public const float RadiationMultiplier = 0.015f;

        private static readonly (int Dx, int Dy)[] CardinalOffsets =
        {
            (1, 0), (-1, 0), (0, 1), (0, -1)
        };

        private float[,] _netHeat;
        private float[,] _cellThermalMass;
        private float[,] _cellConductivity;

        public ChassisGrid(ChassisSpec spec)
        {
            Spec = spec ?? throw new ArgumentNullException(nameof(spec));
            Temperature = new float[spec.Width, spec.Height];
            Armor = new float[spec.Width, spec.Height];
            MaxArmor = new float[spec.Width, spec.Height];
            BorderCells = new bool[spec.Width, spec.Height];
            _netHeat = new float[spec.Width, spec.Height];
            _cellThermalMass = new float[spec.Width, spec.Height];
            _cellConductivity = new float[spec.Width, spec.Height];
            InitializeGridState(spec, preserveCoreRatio: false, previousRatio: 1f);
        }

        public ChassisSpec Spec { get; private set; }
        public float[,] Temperature { get; private set; }
        public float[,] Armor { get; private set; }
        public float[,] MaxArmor { get; private set; }
        public bool[,] BorderCells { get; private set; }
        public List<MountedModule> Mounted { get; } = new();
        public List<ModuleSpec> Cargo { get; } = new();

        public float CoreHp { get; private set; }
        public float MaxCoreHp { get; private set; }
        public bool IsDestroyed => CoreHp <= 0f;
        public int HitSequence { get; private set; }
        public int LastHitX { get; private set; }
        public int LastHitY { get; private set; }

        public static bool CanFit(HardpointSpec hp, ModuleSpec mod) =>
            mod.Kind == hp.Kind && mod.Width <= hp.Width && mod.Height <= hp.Height;

        public HardpointSpec? FindHardpoint(string hardpointId)
        {
            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                if (Spec.Hardpoints[i].Id == hardpointId)
                {
                    return Spec.Hardpoints[i];
                }
            }
            return null;
        }

        public bool IsHardpointOperational(HardpointSpec hp)
        {
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    int y = hp.Y + dy;
                    if (Spec.IsActive(x, y) && Armor[x, y] > 0.01f)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public bool IsHardpointOperational(string hardpointId) =>
            FindHardpoint(hardpointId) is { } hp && IsHardpointOperational(hp);

        public MountedModule? GetMountedOn(string hardpointId)
        {
            for (int i = 0; i < Mounted.Count; i++)
            {
                if (Mounted[i].HardpointId == hardpointId)
                {
                    return Mounted[i];
                }
            }
            return null;
        }

        public bool TryMount(ModuleSpec mod, string hardpointId, List<ModuleSpec>? displacedOut = null, bool grantNewArmorDelta = true)
        {
            var hp = FindHardpoint(hardpointId);
            if (hp is null || !CanFit(hp, mod))
            {
                return false;
            }

            var existing = GetMountedOn(hardpointId);
            if (existing is not null)
            {
                Mounted.Remove(existing);
                if (Cargo.Count < Spec.CargoCapacity)
                {
                    Cargo.Add(existing.Spec);
                }
                else
                {
                    displacedOut?.Add(existing.Spec);
                }
            }

            float avgTemp = GetHardpointAverageTemp(hp);
            Mounted.Add(new MountedModule(mod, hardpointId, avgTemp));
            RecalculateArmorAndThermal(grantNewArmorDelta);
            return true;
        }

        public bool TryEquipFromCargo(int cargoIndex, string hardpointId, List<ModuleSpec>? displacedOut = null)
        {
            if (cargoIndex < 0 || cargoIndex >= Cargo.Count)
            {
                return false;
            }

            var mod = Cargo[cargoIndex];
            var hp = FindHardpoint(hardpointId);
            if (hp is null || !CanFit(hp, mod))
            {
                return false;
            }

            Cargo.RemoveAt(cargoIndex);
            if (!TryMount(mod, hardpointId, displacedOut, grantNewArmorDelta: false))
            {
                Cargo.Insert(cargoIndex, mod);
                return false;
            }
            if (mod.Kind == HardpointKind.Weapon && GetMountedOn(hardpointId) is { } newlyMounted)
            {
                WeaponGroupRules.AssignNewlyBoltedWeapon(this, newlyMounted);
            }
            return true;
        }

        public bool TryAddCargo(ModuleSpec mod)
        {
            if (Cargo.Count >= Spec.CargoCapacity)
            {
                return false;
            }
            Cargo.Add(mod);
            return true;
        }

        public HardpointSpec? FindFirstEmptyCompatibleHardpoint(ModuleSpec mod)
        {
            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                var hp = Spec.Hardpoints[i];
                if (GetMountedOn(hp.Id) is null && CanFit(hp, mod))
                {
                    return hp;
                }
            }
            return null;
        }

        public bool TryQuickBoltOrCargo(ModuleSpec mod, out string? boltedHardpointId)
        {
            var freeHp = FindFirstEmptyCompatibleHardpoint(mod);
            if (freeHp is not null && TryMount(mod, freeHp.Id))
            {
                boltedHardpointId = freeHp.Id;
                if (mod.Kind == HardpointKind.Weapon && GetMountedOn(freeHp.Id) is { } newlyMounted)
                {
                    WeaponGroupRules.AssignNewlyBoltedWeapon(this, newlyMounted);
                }
                return true;
            }

            boltedHardpointId = null;
            return TryAddCargo(mod);
        }

        public void InjectHeat(int x, int y, float heat)
        {
            if (!Spec.IsActive(x, y) || heat == 0f)
            {
                return;
            }
            float tm = MathF.Max(1f, _cellThermalMass[x, y]);
            Temperature[x, y] = MathF.Max(AmbientTemp, Temperature[x, y] + heat / tm);
        }

        public void InjectHardpointHeat(string hardpointId, float heat)
        {
            var hp = FindHardpoint(hardpointId);
            if (hp is null || heat == 0f)
            {
                return;
            }

            int activeCells = CountActiveCellsInHardpoint(hp);
            if (activeCells == 0)
            {
                return;
            }

            float perCell = heat / activeCells;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    int y = hp.Y + dy;
                    if (Spec.IsActive(x, y))
                    {
                        InjectHeat(x, y, perCell);
                    }
                }
            }
        }

        public void StepHeat(float dt)
        {
            if (dt <= 0f)
            {
                return;
            }

            int w = Spec.Width;
            int h = Spec.Height;
            int substeps = Math.Max(1, (int)MathF.Ceiling(dt / 0.02f));
            float subDt = dt / substeps;

            for (int step = 0; step < substeps; step++)
            {
                Array.Clear(_netHeat, 0, _netHeat.Length);

                // 4-neighbor weighted conduction (conservative pairwise transfer)
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!Spec.IsActive(x, y))
                        {
                            continue;
                        }

                        float t = Temperature[x, y];
                        float c = _cellConductivity[x, y];

                        if (x + 1 < w && Spec.IsActive(x + 1, y))
                        {
                            float pairCond = 0.5f * (c + _cellConductivity[x + 1, y]);
                            float flow = pairCond * (Temperature[x + 1, y] - t) * subDt;
                            _netHeat[x, y] += flow;
                            _netHeat[x + 1, y] -= flow;
                        }

                        if (y + 1 < h && Spec.IsActive(x, y + 1))
                        {
                            float pairCond = 0.5f * (c + _cellConductivity[x, y + 1]);
                            float flow = pairCond * (Temperature[x, y + 1] - t) * subDt;
                            _netHeat[x, y] += flow;
                            _netHeat[x, y + 1] -= flow;
                        }
                    }
                }

                // Border-only radiative cooling
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!Spec.IsActive(x, y) || !BorderCells[x, y])
                        {
                            continue;
                        }

                        float t = MathF.Max(0f, Temperature[x, y]);
                        float radLoss = MathF.Pow(t, RadiationExponent) * RadiationMultiplier * subDt;
                        _netHeat[x, y] -= radLoss;
                    }
                }

                // Active radiator cooling scaled by radiator's Performance(temp)
                for (int i = 0; i < Mounted.Count; i++)
                {
                    var mod = Mounted[i];
                    if (mod.Spec.Kind != HardpointKind.Radiator || mod.Spec.CoolingPower <= 0f)
                    {
                        continue;
                    }

                    var hp = FindHardpoint(mod.HardpointId);
                    if (hp is null)
                    {
                        continue;
                    }

                    float perf = mod.Spec.Performance(mod.CurrentTemp);
                    if (perf <= 0f)
                    {
                        continue;
                    }

                    int activeCells = CountActiveCellsInHardpoint(hp);
                    if (activeCells == 0)
                    {
                        continue;
                    }

                    float coolPerCell = (mod.Spec.CoolingPower * perf * subDt) / activeCells;
                    for (int dy = 0; dy < hp.Height; dy++)
                    {
                        for (int dx = 0; dx < hp.Width; dx++)
                        {
                            int cx = hp.X + dx;
                            int cy = hp.Y + dy;
                            if (Spec.IsActive(cx, cy))
                            {
                                _netHeat[cx, cy] -= coolPerCell;
                            }
                        }
                    }
                }

                // Integrate temperature with desert ambient floor
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!Spec.IsActive(x, y))
                        {
                            Temperature[x, y] = AmbientTemp;
                            continue;
                        }

                        float tm = MathF.Max(1f, _cellThermalMass[x, y]);
                        float next = Temperature[x, y] + _netHeat[x, y] / tm;
                        Temperature[x, y] = MathF.Max(AmbientTemp, next);
                    }
                }

                UpdateMountedTelemetry();
            }
        }

        public HitResult ApplyHit(float localRight, float localForward, float localHeightNorm, float damage, float heatTransfer)
        {
            (int cx, int cy) = ResolveHitCell(localRight, localForward, localHeightNorm);
            if (!Spec.IsActive(cx, cy))
            {
                return new HitResult(0, 0, 0f, 0f, IsDestroyed);
            }

            if (heatTransfer > 0f)
            {
                InjectHeat(cx, cy, heatTransfer);
            }

            float absorbed = MathF.Min(Armor[cx, cy], MathF.Max(0f, damage));
            Armor[cx, cy] -= absorbed;
            float spill = MathF.Max(0f, damage - absorbed);

            if (spill > 0f && CoreHp > 0f)
            {
                CoreHp = MathF.Max(0f, CoreHp - spill);
            }

            HitSequence++;
            LastHitX = cx;
            LastHitY = cy;

            return new HitResult(cx, cy, absorbed, spill, IsDestroyed);
        }

        public const float SalvagedWreckArmorRatio = 0.45f;

        public (float CoreDelta, float ArmorDelta) ApplyProportionalRepair(
            float coreFraction,
            float armorFraction,
            float cooldownCelsius = 0f)
        {
            float clampedCoreFrac = MathF.Max(0f, coreFraction);
            float clampedArmorFrac = MathF.Max(0f, armorFraction);

            float prevCore = CoreHp;
            if (clampedCoreFrac > 0f && CoreHp < MaxCoreHp)
            {
                CoreHp = MathF.Min(MaxCoreHp, CoreHp + MaxCoreHp * clampedCoreFrac);
            }
            float coreDelta = MathF.Max(0f, CoreHp - prevCore);

            float armorDelta = 0f;
            int w = Spec.Width;
            int h = Spec.Height;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (!Spec.IsActive(x, y))
                    {
                        continue;
                    }

                    if (clampedArmorFrac > 0f && Armor[x, y] < MaxArmor[x, y])
                    {
                        float prev = Armor[x, y];
                        float next = MathF.Min(MaxArmor[x, y], prev + MaxArmor[x, y] * clampedArmorFrac);
                        Armor[x, y] = next;
                        armorDelta += MathF.Max(0f, next - prev);
                    }

                    if (cooldownCelsius > 0f && Temperature[x, y] > AmbientTemp)
                    {
                        Temperature[x, y] = MathF.Max(AmbientTemp, Temperature[x, y] - cooldownCelsius);
                    }
                }
            }

            if (cooldownCelsius > 0f)
            {
                UpdateMountedTelemetry();
            }

            return (coreDelta, armorDelta);
        }

        public List<ModuleSpec> SwapChassis(ChassisSpec next, float initialArmorRatio = 1f)
        {
            if (next is null)
            {
                throw new ArgumentNullException(nameof(next));
            }

            float clampedArmorRatio = Math.Clamp(initialArmorRatio, 0f, 1f);
            var previousMounted = new List<ModuleSpec>(Mounted.Count);
            for (int i = 0; i < Mounted.Count; i++)
            {
                previousMounted.Add(Mounted[i].Spec);
            }
            var previousCargo = new List<ModuleSpec>(Cargo);
            float coreRatio = MaxCoreHp > 0f ? CoreHp / MaxCoreHp : 1f;

            Mounted.Clear();
            Cargo.Clear();

            Spec = next;
            Temperature = new float[next.Width, next.Height];
            Armor = new float[next.Width, next.Height];
            MaxArmor = new float[next.Width, next.Height];
            BorderCells = new bool[next.Width, next.Height];
            _netHeat = new float[next.Width, next.Height];
            _cellThermalMass = new float[next.Width, next.Height];
            _cellConductivity = new float[next.Width, next.Height];

            InitializeGridState(next, preserveCoreRatio: true, previousRatio: coreRatio, initialArmorRatio: clampedArmorRatio);

            var dropped = new List<ModuleSpec>();

            // Transfer every mounted module that fits a free hardpoint on the new chassis
            foreach (var mod in previousMounted)
            {
                HardpointSpec? chosen = null;
                for (int i = 0; i < next.Hardpoints.Length; i++)
                {
                    var hp = next.Hardpoints[i];
                    if (GetMountedOn(hp.Id) is null && CanFit(hp, mod))
                    {
                        chosen = hp;
                        break;
                    }
                }

                if (chosen is not null)
                {
                    Mounted.Add(new MountedModule(mod, chosen.Id, AmbientTemp));
                }
                else if (Cargo.Count < next.CargoCapacity)
                {
                    Cargo.Add(mod);
                }
                else
                {
                    dropped.Add(mod);
                }
            }

            foreach (var item in previousCargo)
            {
                if (Cargo.Count < next.CargoCapacity)
                {
                    Cargo.Add(item);
                }
                else
                {
                    dropped.Add(item);
                }
            }

            WeaponGroupRules.GenerateWeaponGroups(this);
            RecalculateArmorAndThermal(grantNewArmorDelta: false);
            for (int y = 0; y < next.Height; y++)
            {
                for (int x = 0; x < next.Width; x++)
                {
                    Armor[x, y] = next.IsActive(x, y) ? MaxArmor[x, y] * clampedArmorRatio : 0f;
                }
            }
            UpdateMountedTelemetry();
            return dropped;
        }

        private bool IsOccupiedByHardpoint(int x, int y)
        {
            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                var hp = Spec.Hardpoints[i];
                if (x >= hp.X && x < hp.X + hp.Width && y >= hp.Y && y < hp.Y + hp.Height)
                {
                    return true;
                }
            }
            return false;
        }

        public void GetLegIntegrities(Span<float> outLegs)
        {
            if (Spec.Plane == GridPlane.Coronal)
            {
                int legStartY = Spec.Height <= 5
                    ? Math.Max(0, Spec.Height - 1)
                    : Math.Max(0, Spec.Height - 2);
                int leftMaxX = Spec.Width / 2;
                int rightMinX = (Spec.Width + 1) / 2;
                float curL = 0f, maxL = 0f, curR = 0f, maxR = 0f;

                for (int y = legStartY; y < Spec.Height; y++)
                {
                    for (int x = 0; x < Spec.Width; x++)
                    {
                        if (!Spec.IsActive(x, y) || IsOccupiedByHardpoint(x, y))
                        {
                            continue;
                        }
                        if (x < leftMaxX)
                        {
                            curL += Armor[x, y];
                            maxL += MaxArmor[x, y];
                        }
                        else if (x >= rightMinX)
                        {
                            curR += Armor[x, y];
                            maxR += MaxArmor[x, y];
                        }
                    }
                }

                if (outLegs.Length > 0)
                {
                    outLegs[0] = maxL > 0f ? 0.25f + 0.75f * Math.Clamp(curL / maxL, 0f, 1f) : 1f;
                }
                if (outLegs.Length > 1)
                {
                    outLegs[1] = maxR > 0f ? 0.25f + 0.75f * Math.Clamp(curR / maxR, 0f, 1f) : 1f;
                }
                for (int i = 2; i < outLegs.Length; i++)
                {
                    outLegs[i] = 1f;
                }
                return;
            }

            if (Spec.IsWalker)
            {
                int midXLeft = Spec.Width / 2;
                int midXRight = (Spec.Width + 1) / 2;
                int midY = Spec.Height / 2;
                Span<float> cur = stackalloc float[4];
                Span<float> max = stackalloc float[4];

                for (int y = 0; y < Spec.Height; y++)
                {
                    int rowBase = y < midY ? 0 : 2;
                    for (int x = 0; x < Spec.Width; x++)
                    {
                        if (!Spec.IsActive(x, y))
                        {
                            continue;
                        }
                        int legIdx;
                        if (x < midXLeft)
                        {
                            legIdx = rowBase;
                        }
                        else if (x >= midXRight)
                        {
                            legIdx = rowBase + 1;
                        }
                        else
                        {
                            continue;
                        }
                        cur[legIdx] += Armor[x, y];
                        max[legIdx] += MaxArmor[x, y];
                    }
                }

                int count = Math.Min(4, outLegs.Length);
                for (int i = 0; i < count; i++)
                {
                    outLegs[i] = max[i] > 0f ? 0.25f + 0.75f * Math.Clamp(cur[i] / max[i], 0f, 1f) : 1f;
                }
                for (int i = 4; i < outLegs.Length; i++)
                {
                    outLegs[i] = 1f;
                }
                return;
            }

            outLegs.Fill(1f);
        }

        public float LegIntegrity
        {
            get
            {
                if (!Spec.IsWalker)
                {
                    return 1f;
                }

                Span<float> legs = stackalloc float[4];
                GetLegIntegrities(legs);
                return Spec.Plane == GridPlane.Dorsal
                    ? (legs[0] + legs[1] + legs[2] + legs[3]) * 0.25f
                    : (legs[0] + legs[1]) * 0.5f;
            }
        }

        public float ComputeEngineThermalPerformance()
        {
            float sum = 0f;
            int count = 0;
            for (int i = 0; i < Mounted.Count; i++)
            {
                var m = Mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    sum += m.CurrentPerformance;
                    count++;
                }
            }
            return count > 0 ? Math.Clamp(sum / count, 0f, 1f) : 0.4f;
        }

        public float ComputeDriveThrust()
        {
            float engineThrust = 0f;
            float enginePerfSum = 0f;
            int engineCount = 0;

            for (int i = 0; i < Mounted.Count; i++)
            {
                var m = Mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    engineThrust += m.Spec.ThrustBonus * m.CurrentPerformance;
                    enginePerfSum += m.CurrentPerformance;
                    engineCount++;
                }
            }

            float baseFactor = engineCount > 0 ? Math.Clamp(enginePerfSum / engineCount, 0.25f, 1f) : 0.4f;
            return (Spec.BaseThrust * baseFactor + engineThrust) * LegIntegrity;
        }

        public float ComputeTurnRate()
        {
            float bonus = 0f;
            float enginePerfSum = 0f;
            int engineCount = 0;

            for (int i = 0; i < Mounted.Count; i++)
            {
                var m = Mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    bonus += m.Spec.TurnBonus * m.CurrentPerformance;
                    enginePerfSum += m.CurrentPerformance;
                    engineCount++;
                }
            }

            float baseFactor = engineCount > 0 ? Math.Clamp(enginePerfSum / engineCount, 0.35f, 1f) : 0.5f;
            return (Spec.BaseTurnRate * baseFactor + bonus) * (0.5f + 0.5f * LegIntegrity);
        }

        public float TotalArmorRatio()
        {
            float cur = 0f;
            float max = 0f;
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y))
                    {
                        continue;
                    }
                    cur += Armor[x, y];
                    max += MaxArmor[x, y];
                }
            }
            return max > 0f ? cur / max : 0f;
        }

        public float BaseHullArmorRatio()
        {
            int w = Spec.Width;
            int h = Spec.Height;
            int totalCells = w * h;
            if (totalCells <= 0)
            {
                return 0f;
            }

            Span<float> baseMax = totalCells <= 256 ? stackalloc float[totalCells] : new float[totalCells];
            Span<float> modBonus = totalCells <= 256 ? stackalloc float[totalCells] : new float[totalCells];

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (Spec.IsActive(x, y))
                    {
                        baseMax[y * w + x] = Spec.BaseCellArmor;
                    }
                }
            }

            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                var hp = Spec.Hardpoints[i];
                if (hp.ArmorBonus == 0f)
                {
                    continue;
                }
                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        int y = hp.Y + dy;
                        if (Spec.IsActive(x, y))
                        {
                            baseMax[y * w + x] += hp.ArmorBonus;
                        }
                    }
                }
            }

            for (int i = 0; i < Mounted.Count; i++)
            {
                var mod = Mounted[i];
                if (mod.Spec.ArmorBonus <= 0f)
                {
                    continue;
                }
                var hp = FindHardpoint(mod.HardpointId);
                if (hp is null)
                {
                    continue;
                }
                int activeCells = CountActiveCellsInHardpoint(hp);
                if (activeCells <= 0)
                {
                    continue;
                }
                float armorShare = mod.Spec.ArmorBonus / activeCells;
                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        int y = hp.Y + dy;
                        if (Spec.IsActive(x, y))
                        {
                            modBonus[y * w + x] += armorShare;
                        }
                    }
                }
            }

            float cur = 0f;
            float max = 0f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (!Spec.IsActive(x, y))
                    {
                        continue;
                    }
                    int idx = y * w + x;
                    float bMax = baseMax[idx];
                    float hullCur = Math.Clamp(Armor[x, y] - modBonus[idx], 0f, bMax);
                    cur += hullCur;
                    max += bMax;
                }
            }

            return max > 0f ? cur / max : 0f;
        }

        public float ComputeMaxThermalRatio()
        {
            float worst = 0f;
            for (int i = 0; i < Mounted.Count; i++)
            {
                var m = Mounted[i];
                float span = MathF.Max(1f, m.Spec.MaxTemp - AmbientTemp);
                float ratio = Math.Clamp((m.CurrentTemp - AmbientTemp) / span, 0f, 1.5f);
                if (ratio > worst) worst = ratio;
            }
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y)) continue;
                    float ratio = Math.Clamp((Temperature[x, y] - AmbientTemp) / 380f, 0f, 1.5f);
                    if (ratio > worst) worst = ratio;
                }
            }
            return worst;
        }

        public byte[] QuantizeArmorBytes()
        {
            int count = 0;
            for (int y = 0; y < Spec.Height; y++)
                for (int x = 0; x < Spec.Width; x++)
                    if (Spec.IsActive(x, y)) count++;

            var bytes = new byte[count];
            QuantizeArmorBytes(bytes);
            return bytes;
        }

        public int QuantizeArmorBytes(Span<byte> dest)
        {
            int idx = 0;
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y)) continue;
                    if (idx >= dest.Length) return idx;
                    float max = MathF.Max(0.01f, MaxArmor[x, y]);
                    float ratio = Math.Clamp(Armor[x, y] / max, 0f, 1f);
                    dest[idx++] = (byte)Math.Clamp((int)MathF.Round(ratio * 255f), 0, 255);
                }
            }
            return idx;
        }

        public void ApplyReplicatedArmorBytes(ReadOnlySpan<byte> armorBytes)
        {
            int idx = 0;
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y)) continue;
                    if (idx >= armorBytes.Length) return;
                    Armor[x, y] = MaxArmor[x, y] * (armorBytes[idx++] / 255f);
                }
            }
        }

        public void ApplyReplicatedRepair(float newCoreHp, ReadOnlySpan<byte> armorBytes)
        {
            CoreHp = Math.Clamp(newCoreHp, 0f, MaxCoreHp);
            if (!armorBytes.IsEmpty)
            {
                ApplyReplicatedArmorBytes(armorBytes);
            }
        }

        public void ApplyReplicatedCoreHp(float newCoreHp)
        {
            CoreHp = Math.Clamp(newCoreHp, 0f, MaxCoreHp);
        }

        public void ApplyReplicatedDamage(int cellX, int cellY, float cellArmor, float cellTemp, float coreHp, int hitSequence)
        {
            if (Spec.IsActive(cellX, cellY))
            {
                Armor[cellX, cellY] = MathF.Max(0f, cellArmor);
                Temperature[cellX, cellY] = MathF.Max(AmbientTemp, cellTemp);
                LastHitX = cellX;
                LastHitY = cellY;
            }
            CoreHp = MathF.Max(0f, coreHp);
            if (hitSequence > HitSequence)
            {
                HitSequence = hitSequence;
            }
            else
            {
                HitSequence++;
            }
            UpdateMountedTelemetry();
        }

        public void ApplyReplicatedCoreHpRatio(float coreHpRatio, bool alive)
        {
            if (MaxCoreHp <= 0f) return;
            CoreHp = alive
                ? MathF.Max(0.01f, Math.Clamp(coreHpRatio, 0f, 1f) * MaxCoreHp)
                : 0f;
        }

        public void ApplyReplicatedThermal(ReadOnlySpan<byte> quantizedCellTemps, ReadOnlySpan<float> mountedTemps, ReadOnlySpan<float> mountedCooldowns)
        {
            int idx = 0;
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y)) continue;
                    if (idx < quantizedCellTemps.Length)
                    {
                        Temperature[x, y] = AmbientTemp + quantizedCellTemps[idx++] * 2.0f;
                    }
                }
            }

            for (int i = 0; i < Mounted.Count; i++)
            {
                if (i < mountedTemps.Length)
                {
                    Mounted[i].CurrentTemp = mountedTemps[i];
                    Mounted[i].CurrentPerformance = Mounted[i].Spec.Performance(mountedTemps[i]);
                }
                if (i < mountedCooldowns.Length)
                {
                    Mounted[i].Cooldown = mountedCooldowns[i];
                }
            }
        }

        public void ApplyReplicatedLoadout(
            ChassisSpec spec,
            float coreHp,
            float maxCoreHp,
            ReadOnlySpan<byte> armorBytes,
            IReadOnlyList<(string ModuleId, string HardpointId, byte FireGroupMask)> mounted,
            IReadOnlyList<string>? cargoIds,
            Func<string, ModuleSpec?> moduleResolver)
        {
            if (!string.Equals(Spec.Id, spec.Id, StringComparison.Ordinal))
            {
                Spec = spec;
                Temperature = new float[spec.Width, spec.Height];
                Armor = new float[spec.Width, spec.Height];
                MaxArmor = new float[spec.Width, spec.Height];
                BorderCells = new bool[spec.Width, spec.Height];
                _netHeat = new float[spec.Width, spec.Height];
                _cellThermalMass = new float[spec.Width, spec.Height];
                _cellConductivity = new float[spec.Width, spec.Height];
                InitializeGridState(spec, preserveCoreRatio: false, previousRatio: 1f);
            }

            Mounted.Clear();
            for (int i = 0; i < mounted.Count; i++)
            {
                var (modId, hpId, fireGroupMask) = mounted[i];
                var modSpec = moduleResolver(modId);
                if (modSpec is not null)
                {
                    Mounted.Add(new MountedModule(modSpec, hpId, AmbientTemp, fireGroupMask));
                }
            }

            if (cargoIds is not null)
            {
                Cargo.Clear();
                for (int i = 0; i < cargoIds.Count; i++)
                {
                    var modSpec = moduleResolver(cargoIds[i]);
                    if (modSpec is not null)
                    {
                        Cargo.Add(modSpec);
                    }
                }
            }

            RecalculateArmorAndThermal(grantNewArmorDelta: false);
            MaxCoreHp = maxCoreHp > 0f ? maxCoreHp : MaxCoreHp;
            CoreHp = Math.Clamp(coreHp, 0f, MaxCoreHp);
            ApplyReplicatedArmorBytes(armorBytes);
            UpdateMountedTelemetry();
        }

        private (int X, int Y) ResolveHitCell(float localRight, float localForward, float localHeightNorm)
        {
            int w = Spec.Width;
            int h = Spec.Height;

            if (Spec.Plane == GridPlane.Coronal)
            {
                float targetX = (Math.Clamp(localRight, -1f, 1f) * 0.5f + 0.5f) * (w - 1);
                float targetY = (1f - Math.Clamp(localHeightNorm, 0f, 1f)) * (h - 1);

                int bestX = 0;
                int bestY = 0;
                float bestDistSq = float.PositiveInfinity;

                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!Spec.IsActive(x, y))
                        {
                            continue;
                        }
                        float dx = x - targetX;
                        float dy = y - targetY;
                        float d2 = dx * dx + dy * dy;
                        if (d2 < bestDistSq)
                        {
                            bestDistSq = d2;
                            bestX = x;
                            bestY = y;
                        }
                    }
                }
                return (bestX, bestY);
            }

            // GridPlane.Dorsal: map (localRight, localForward) onto the outer active cell facing the hit.
            // Row y=0 is front (+localForward), row y=Height-1 is rear (-localForward).
            float dirX = localRight;
            float dirY = -localForward;
            float len = MathF.Sqrt(dirX * dirX + dirY * dirY);
            if (len < 1e-4f)
            {
                dirX = 0f;
                dirY = -1f;
            }
            else
            {
                dirX /= len;
                dirY /= len;
            }

            int bestDx = 0;
            int bestDy = 0;
            float bestScore = float.NegativeInfinity;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (!Spec.IsActive(x, y))
                    {
                        continue;
                    }

                    float nx = (x + 0.5f) / w - 0.5f;
                    float ny = (y + 0.5f) / h - 0.5f;

                    float proj = nx * dirX + ny * dirY;
                    float alignPenalty = ((nx - dirX * 0.5f) * (nx - dirX * 0.5f) + (ny - dirY * 0.5f) * (ny - dirY * 0.5f)) * 0.05f;
                    float borderBoost = BorderCells[x, y] ? 0.1f : 0f;
                    float score = proj + borderBoost - alignPenalty;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestDx = x;
                        bestDy = y;
                    }
                }
            }

            return (bestDx, bestDy);
        }

        private void InitializeGridState(ChassisSpec spec, bool preserveCoreRatio, float previousRatio, float initialArmorRatio = 1f)
        {
            int activeCount = 0;
            for (int y = 0; y < spec.Height; y++)
            {
                for (int x = 0; x < spec.Width; x++)
                {
                    Temperature[x, y] = AmbientTemp;
                    if (!spec.IsActive(x, y))
                    {
                        BorderCells[x, y] = false;
                        continue;
                    }

                    activeCount++;
                    bool isBorder = false;
                    for (int i = 0; i < CardinalOffsets.Length; i++)
                    {
                        int nx = x + CardinalOffsets[i].Dx;
                        int ny = y + CardinalOffsets[i].Dy;
                        if (!spec.IsActive(nx, ny))
                        {
                            isBorder = true;
                            break;
                        }
                    }
                    BorderCells[x, y] = isBorder;
                }
            }

            MaxCoreHp = 100f + activeCount * 8f + spec.BaseCellArmor * 2.5f;
            CoreHp = preserveCoreRatio
                ? (previousRatio <= 0f ? 0f : Math.Clamp(MaxCoreHp * previousRatio, 1e-3f, MaxCoreHp))
                : MaxCoreHp;

            float clampedArmorRatio = Math.Clamp(initialArmorRatio, 0f, 1f);
            RecalculateArmorAndThermal(grantNewArmorDelta: false);
            for (int y = 0; y < spec.Height; y++)
            {
                for (int x = 0; x < spec.Width; x++)
                {
                    Armor[x, y] = MaxArmor[x, y] * clampedArmorRatio;
                }
            }
        }

        private void RecalculateArmorAndThermal(bool grantNewArmorDelta)
        {
            int w = Spec.Width;
            int h = Spec.Height;

            float[,] previousMax = (float[,])MaxArmor.Clone();

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (!Spec.IsActive(x, y))
                    {
                        MaxArmor[x, y] = 0f;
                        Armor[x, y] = 0f;
                        _cellThermalMass[x, y] = 1f;
                        _cellConductivity[x, y] = 0f;
                        continue;
                    }

                    MaxArmor[x, y] = Spec.BaseCellArmor;
                    _cellThermalMass[x, y] = Spec.BaseCellThermalMass;
                    _cellConductivity[x, y] = Spec.HullConductivity;
                }
            }

            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                var hp = Spec.Hardpoints[i];
                if (hp.ArmorBonus == 0f)
                {
                    continue;
                }

                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        int y = hp.Y + dy;
                        if (Spec.IsActive(x, y))
                        {
                            MaxArmor[x, y] += hp.ArmorBonus;
                        }
                    }
                }
            }

            for (int i = 0; i < Mounted.Count; i++)
            {
                var mod = Mounted[i];
                var hp = FindHardpoint(mod.HardpointId);
                if (hp is null)
                {
                    continue;
                }

                int activeCells = CountActiveCellsInHardpoint(hp);
                if (activeCells == 0)
                {
                    continue;
                }

                float tmShare = mod.Spec.ThermalMass / activeCells;
                float armorShare = mod.Spec.ArmorBonus / activeCells;

                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        int y = hp.Y + dy;
                        if (!Spec.IsActive(x, y))
                        {
                            continue;
                        }

                        _cellThermalMass[x, y] += tmShare;
                        _cellConductivity[x, y] = MathF.Max(_cellConductivity[x, y], mod.Spec.Conductivity);
                        MaxArmor[x, y] += armorShare;
                    }
                }
            }

            if (grantNewArmorDelta)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (!Spec.IsActive(x, y))
                        {
                            continue;
                        }
                        float delta = MaxArmor[x, y] - previousMax[x, y];
                        if (delta > 0f)
                        {
                            Armor[x, y] = MathF.Min(MaxArmor[x, y], Armor[x, y] + delta);
                        }
                        else
                        {
                            Armor[x, y] = MathF.Min(Armor[x, y], MaxArmor[x, y]);
                        }
                    }
                }
            }
        }

        private int CountActiveCellsInHardpoint(HardpointSpec hp)
        {
            int count = 0;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    if (Spec.IsActive(hp.X + dx, hp.Y + dy))
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        private float GetHardpointAverageTemp(HardpointSpec hp)
        {
            float sum = 0f;
            int count = 0;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    int y = hp.Y + dy;
                    if (Spec.IsActive(x, y))
                    {
                        sum += Temperature[x, y];
                        count++;
                    }
                }
            }
            return count > 0 ? sum / count : AmbientTemp;
        }

        private void UpdateMountedTelemetry()
        {
            for (int i = 0; i < Mounted.Count; i++)
            {
                var mod = Mounted[i];
                var hp = FindHardpoint(mod.HardpointId);
                if (hp is null)
                {
                    continue;
                }
                float avgTemp = GetHardpointAverageTemp(hp);
                mod.CurrentTemp = avgTemp;
                mod.CurrentPerformance = mod.Spec.Performance(avgTemp);
            }
        }
    }
}
