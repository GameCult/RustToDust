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
        public int HardpointIndex { get; internal set; } = -1;
        public float Cooldown { get; set; }
        public float CurrentTemp { get; set; }
        public float CurrentPerformance { get; set; }
        public bool ThermalLocked { get; set; }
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
        bool CoreDestroyed,
        int ComponentsDestroyed = 0);

    public readonly struct GridCellView<T>
    {
        private readonly T[] _data;
        private readonly int _width;

        internal GridCellView(T[] data, int width)
        {
            _data = data;
            _width = width;
        }

        public ref T this[int x, int y] => ref _data[y * _width + x];
        public ReadOnlySpan<T> AsSpan() => _data;
    }

    public sealed class ChassisGrid
    {
        public const float AmbientTemp = 20f;
        public const float RadiationExponent = 1.6f;
        public const float RadiationMultiplier = 0.0040f;
        public const float ThermalCapacitanceScale = 0.11f;
        public const float ThermalConductionScale = 0.22f;
        public const float WeaponLockoutDropCelsius = 25f;

        private static readonly (int Dx, int Dy)[] CardinalOffsets =
        {
            (1, 0), (-1, 0), (0, 1), (0, -1)
        };

        private float[] _temperature = Array.Empty<float>();
        private float[] _armor = Array.Empty<float>();
        private float[] _maxArmor = Array.Empty<float>();
        private bool[] _borderCells = Array.Empty<bool>();
        private float[] _netHeat = Array.Empty<float>();
        private float[] _cellThermalMass = Array.Empty<float>();
        private float[] _cellConductivity = Array.Empty<float>();

        public ChassisGrid(ChassisSpec spec)
        {
            Spec = spec ?? throw new ArgumentNullException(nameof(spec));
            AllocateCellBuffers(spec);
            InitializeGridState(spec, initialCoreHpRatio: 1f);
        }

        private void AllocateCellBuffers(ChassisSpec spec)
        {
            int len = spec.Width * spec.Height;
            _temperature = new float[len];
            _armor = new float[len];
            _maxArmor = new float[len];
            _borderCells = new bool[len];
            _netHeat = new float[len];
            _cellThermalMass = new float[len];
            _cellConductivity = new float[len];
            Temperature = new GridCellView<float>(_temperature, spec.Width);
            Armor = new GridCellView<float>(_armor, spec.Width);
            MaxArmor = new GridCellView<float>(_maxArmor, spec.Width);
            BorderCells = new GridCellView<bool>(_borderCells, spec.Width);
        }

        public ChassisSpec Spec { get; private set; }
        public GridCellView<float> Temperature { get; private set; }
        public GridCellView<float> Armor { get; private set; }
        public GridCellView<float> MaxArmor { get; private set; }
        public GridCellView<bool> BorderCells { get; private set; }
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

        public int FindHardpointIndex(string hardpointId)
        {
            var hps = Spec.Hardpoints;
            for (int i = 0; i < hps.Length; i++)
            {
                if (hps[i].Id == hardpointId)
                {
                    return i;
                }
            }
            return -1;
        }

        public HardpointSpec? FindHardpoint(string hardpointId)
        {
            int idx = FindHardpointIndex(hardpointId);
            return idx >= 0 ? Spec.Hardpoints[idx] : null;
        }

        public HardpointSpec? ResolveHardpoint(MountedModule mod)
        {
            int idx = mod.HardpointIndex;
            var hps = Spec.Hardpoints;
            if ((uint)idx < (uint)hps.Length && hps[idx].Id == mod.HardpointId)
            {
                return hps[idx];
            }
            return FindHardpoint(mod.HardpointId);
        }

        public void RefreshHardpointIndices()
        {
            for (int i = 0; i < Mounted.Count; i++)
            {
                Mounted[i].HardpointIndex = FindHardpointIndex(Mounted[i].HardpointId);
            }
        }

        public bool IsHardpointOperational(HardpointSpec hp)
        {
            int w = Spec.Width;
            int h = Spec.Height;
            var mask = Spec.Mask;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                int y = hp.Y + dy;
                if ((uint)y >= (uint)h)
                {
                    continue;
                }
                int row = y * w;
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    if ((uint)x < (uint)w && mask[row + x] && _armor[row + x] > 0.01f)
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
            int hpIdx = FindHardpointIndex(hardpointId);
            if (hpIdx < 0)
            {
                return false;
            }
            var hp = Spec.Hardpoints[hpIdx];
            if (!CanFit(hp, mod) || !IsHardpointOperational(hp))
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
            var mounted = new MountedModule(mod, hardpointId, avgTemp)
            {
                HardpointIndex = hpIdx
            };
            Mounted.Add(mounted);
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
            if (hp is null || !CanFit(hp, mod) || !IsHardpointOperational(hp))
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

        public int CountMountedKind(HardpointKind kind)
        {
            int count = 0;
            for (int i = 0; i < Mounted.Count; i++)
            {
                if (Mounted[i].Spec.Kind == kind)
                {
                    count++;
                }
            }
            return count;
        }

        public bool CanJettisonMounted(string hardpointId)
        {
            if (string.IsNullOrEmpty(hardpointId))
            {
                return false;
            }
            var existing = GetMountedOn(hardpointId);
            if (existing is null)
            {
                return false;
            }
            if (existing.Spec.Kind == HardpointKind.Engine && CountMountedKind(HardpointKind.Engine) <= 1)
            {
                return false;
            }
            return true;
        }

        public bool TryJettisonMounted(string hardpointId, out ModuleSpec? removedSpec)
        {
            removedSpec = null;
            if (!CanJettisonMounted(hardpointId))
            {
                return false;
            }
            var existing = GetMountedOn(hardpointId);
            if (existing is null)
            {
                return false;
            }
            Mounted.Remove(existing);
            removedSpec = existing.Spec;
            RecalculateArmorAndThermal(grantNewArmorDelta: false);
            UpdateMountedTelemetry();
            return true;
        }

        public bool TryJettisonCargo(int cargoIndex, out ModuleSpec? removedSpec)
        {
            if ((uint)cargoIndex >= (uint)Cargo.Count)
            {
                removedSpec = null;
                return false;
            }
            removedSpec = Cargo[cargoIndex];
            Cargo.RemoveAt(cargoIndex);
            return true;
        }

        public HardpointSpec? FindFirstEmptyCompatibleHardpoint(ModuleSpec mod)
        {
            for (int i = 0; i < Spec.Hardpoints.Length; i++)
            {
                var hp = Spec.Hardpoints[i];
                if (GetMountedOn(hp.Id) is null && CanFit(hp, mod) && IsHardpointOperational(hp))
                {
                    return hp;
                }
            }
            return null;
        }

        public bool TryQuickBoltOrCargo(ModuleSpec mod, out string? boltedHardpointId, bool grantNewArmorDelta = true)
        {
            var freeHp = FindFirstEmptyCompatibleHardpoint(mod);
            if (freeHp is not null && TryMount(mod, freeHp.Id, grantNewArmorDelta: grantNewArmorDelta))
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
            int idx = y * Spec.Width + x;
            float tm = MathF.Max(0.5f, _cellThermalMass[idx]);
            _temperature[idx] = MathF.Max(AmbientTemp, _temperature[idx] + heat / tm);
        }

        public void InjectHardpointHeat(HardpointSpec hp, float heat)
        {
            if (heat == 0f)
            {
                return;
            }

            int activeCells = CountActiveCellsInHardpoint(hp);
            if (activeCells == 0)
            {
                return;
            }

            int w = Spec.Width;
            int h = Spec.Height;
            var mask = Spec.Mask;
            float perCell = heat / activeCells;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                int y = hp.Y + dy;
                if ((uint)y >= (uint)h)
                {
                    continue;
                }
                int row = y * w;
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    if ((uint)x < (uint)w && mask[row + x])
                    {
                        int idx = row + x;
                        float tm = MathF.Max(0.5f, _cellThermalMass[idx]);
                        _temperature[idx] = MathF.Max(AmbientTemp, _temperature[idx] + perCell / tm);
                    }
                }
            }
        }

        public void InjectHardpointHeat(string hardpointId, float heat)
        {
            var hp = FindHardpoint(hardpointId);
            if (hp is null || heat == 0f)
            {
                return;
            }
            InjectHardpointHeat(hp, heat);
        }

        public void StepHeat(float dt, float ambientCoolingMultiplier = 1f)
        {
            if (dt <= 0f)
            {
                return;
            }

            float coolMult = MathF.Max(0.1f, ambientCoolingMultiplier);

            int w = Spec.Width;
            int h = Spec.Height;
            int len = w * h;
            var mask = Spec.Mask;
            var temp = _temperature;
            var netHeat = _netHeat;
            var cond = _cellConductivity;
            var tMass = _cellThermalMass;
            var border = _borderCells;
            int substeps = Math.Max(1, (int)MathF.Ceiling(dt / 0.02f));
            float subDt = dt / substeps;

            for (int step = 0; step < substeps; step++)
            {
                Array.Clear(netHeat, 0, len);

                // 4-neighbor weighted conduction (conservative pairwise transfer)
                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    bool hasRowBelow = y + 1 < h;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = row + x;
                        if (!mask[idx])
                        {
                            continue;
                        }

                        float t = temp[idx];
                        float c = cond[idx];

                        if (x + 1 < w && mask[idx + 1])
                        {
                            float pairCond = 0.5f * (c + cond[idx + 1]);
                            float flow = pairCond * (temp[idx + 1] - t) * subDt;
                            netHeat[idx] += flow;
                            netHeat[idx + 1] -= flow;
                        }

                        if (hasRowBelow && mask[idx + w])
                        {
                            float pairCond = 0.5f * (c + cond[idx + w]);
                            float flow = pairCond * (temp[idx + w] - t) * subDt;
                            netHeat[idx] += flow;
                            netHeat[idx + w] -= flow;
                        }
                    }
                }

                // Border-only radiative cooling
                for (int idx = 0; idx < len; idx++)
                {
                    if (!mask[idx] || !border[idx])
                    {
                        continue;
                    }

                    float t = MathF.Max(0f, temp[idx]);
                    float radLoss = MathF.Pow(t, RadiationExponent) * RadiationMultiplier * coolMult * subDt;
                    netHeat[idx] -= radLoss;
                }

                // Active radiator cooling scaled by radiator's Performance(temp)
                for (int i = 0; i < Mounted.Count; i++)
                {
                    var mod = Mounted[i];
                    if (mod.Spec.Kind != HardpointKind.Radiator || mod.Spec.CoolingPower <= 0f)
                    {
                        continue;
                    }

                    var hp = ResolveHardpoint(mod);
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

                    float coolPerCell = (mod.Spec.CoolingPower * perf * coolMult * subDt) / activeCells;
                    for (int dy = 0; dy < hp.Height; dy++)
                    {
                        int cy = hp.Y + dy;
                        if ((uint)cy >= (uint)h)
                        {
                            continue;
                        }
                        int row = cy * w;
                        for (int dx = 0; dx < hp.Width; dx++)
                        {
                            int cx = hp.X + dx;
                            if ((uint)cx < (uint)w && mask[row + cx])
                            {
                                netHeat[row + cx] -= coolPerCell;
                            }
                        }
                    }
                }

                // Integrate temperature with desert ambient floor
                for (int idx = 0; idx < len; idx++)
                {
                    if (!mask[idx])
                    {
                        temp[idx] = AmbientTemp;
                        continue;
                    }

                    float tm = MathF.Max(0.5f, tMass[idx]);
                    float next = temp[idx] + netHeat[idx] / tm;
                    temp[idx] = MathF.Max(AmbientTemp, next);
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
            int componentsDestroyed = 0;
            if (absorbed > 0f)
            {
                float prevArmor = Armor[cx, cy];
                float nextArmor = prevArmor - absorbed;
                Armor[cx, cy] = nextArmor;
                if (prevArmor > 0.01f && nextArmor <= 0.01f && Mounted.Count > 0)
                {
                    for (int i = Mounted.Count - 1; i >= 0; i--)
                    {
                        var hp = ResolveHardpoint(Mounted[i]);
                        if (hp is null ||
                            cx < hp.X || cx >= hp.X + hp.Width ||
                            cy < hp.Y || cy >= hp.Y + hp.Height)
                        {
                            continue;
                        }
                        if (!IsHardpointOperational(hp))
                        {
                            componentsDestroyed++;
                            Mounted.RemoveAt(i);
                        }
                    }
                    if (componentsDestroyed > 0)
                    {
                        RecalculateArmorAndThermal(grantNewArmorDelta: false);
                        UpdateMountedTelemetry();
                    }
                }
            }
            float spill = MathF.Max(0f, damage - absorbed);

            if (spill > 0f && CoreHp > 0f)
            {
                CoreHp = MathF.Max(0f, CoreHp - spill);
            }

            HitSequence++;
            LastHitX = cx;
            LastHitY = cy;

            return new HitResult(cx, cy, absorbed, spill, IsDestroyed, componentsDestroyed);
        }

        public const float SalvagedWreckArmorRatio = 0.45f;
        public const float SalvagedWreckCoreHpRatio = 0.45f;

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

        public List<ModuleSpec> SwapChassis(ChassisSpec next, float initialArmorRatio = 1f, float initialCoreHpRatio = 1f)
        {
            if (next is null)
            {
                throw new ArgumentNullException(nameof(next));
            }

            float clampedArmorRatio = Math.Clamp(initialArmorRatio, 0f, 1f);
            float clampedCoreRatio = Math.Clamp(initialCoreHpRatio, 0f, 1f);
            var previousMounted = new List<ModuleSpec>(Mounted.Count);
            for (int i = 0; i < Mounted.Count; i++)
            {
                previousMounted.Add(Mounted[i].Spec);
            }
            var previousCargo = new List<ModuleSpec>(Cargo);

            Mounted.Clear();
            Cargo.Clear();

            Spec = next;
            AllocateCellBuffers(next);

            InitializeGridState(next, initialCoreHpRatio: clampedCoreRatio, initialArmorRatio: clampedArmorRatio);

            var dropped = new List<ModuleSpec>();

            // Transfer every mounted module that fits a free hardpoint on the new chassis
            foreach (var mod in previousMounted)
            {
                HardpointSpec? chosen = null;
                int chosenIdx = -1;
                for (int i = 0; i < next.Hardpoints.Length; i++)
                {
                    var hp = next.Hardpoints[i];
                    if (GetMountedOn(hp.Id) is null && CanFit(hp, mod))
                    {
                        chosen = hp;
                        chosenIdx = i;
                        break;
                    }
                }

                if (chosen is not null)
                {
                    Mounted.Add(new MountedModule(mod, chosen.Id, AmbientTemp)
                    {
                        HardpointIndex = chosenIdx
                    });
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

        public const float HullHeatGlowStartTempC = 105f;
        public const float HullHeatGlowSpanC = 95f;

        public static float ComputeHullHeatGlowRatio(float tempC) =>
            Math.Clamp((tempC - HullHeatGlowStartTempC) / HullHeatGlowSpanC, 0f, 1f);

        public float ComputeMaxHullHeatGlowRatio()
        {
            float maxGlow = 0f;
            for (int y = 0; y < Spec.Height; y++)
            {
                for (int x = 0; x < Spec.Width; x++)
                {
                    if (!Spec.IsActive(x, y) || Armor[x, y] <= 0.01f)
                    {
                        continue;
                    }
                    float g = ComputeHullHeatGlowRatio(Temperature[x, y]);
                    if (g > maxGlow)
                    {
                        maxGlow = g;
                    }
                }
            }
            return maxGlow * 0.72f;
        }

        public bool IsEngineOverheating(float perfThreshold = 0.70f)
        {
            for (int i = 0; i < Mounted.Count; i++)
            {
                var m = Mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine &&
                    m.CurrentTemp > m.Spec.OptimalTemp &&
                    m.CurrentPerformance < perfThreshold)
                {
                    return true;
                }
            }
            return false;
        }

        public float ComputeEngineSpeedFactor() =>
            0.55f + 0.45f * ComputeEngineThermalPerformance();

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

        public void ApplyReplicatedThermal(
            ReadOnlySpan<byte> quantizedCellTemps,
            ReadOnlySpan<float> mountedTemps,
            ReadOnlySpan<float> mountedCooldowns,
            ReadOnlySpan<bool> mountedThermalLocked = default)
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
                if (i < mountedThermalLocked.Length)
                {
                    Mounted[i].ThermalLocked = mountedThermalLocked[i];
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
                AllocateCellBuffers(spec);
                InitializeGridState(spec, initialCoreHpRatio: 1f);
            }

            Mounted.Clear();
            for (int i = 0; i < mounted.Count; i++)
            {
                var (modId, hpId, fireGroupMask) = mounted[i];
                var modSpec = moduleResolver(modId);
                if (modSpec is not null)
                {
                    Mounted.Add(new MountedModule(modSpec, hpId, AmbientTemp, fireGroupMask)
                    {
                        HardpointIndex = FindHardpointIndex(hpId)
                    });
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

        private void InitializeGridState(ChassisSpec spec, float initialCoreHpRatio = 1f, float initialArmorRatio = 1f)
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

            float clampedCoreRatio = Math.Clamp(initialCoreHpRatio, 0f, 1f);
            MaxCoreHp = 100f + activeCount * 8f + spec.BaseCellArmor * 2.5f;
            CoreHp = clampedCoreRatio <= 0f
                ? 0f
                : Math.Clamp(MaxCoreHp * clampedCoreRatio, 1e-3f, MaxCoreHp);

            float clampedArmorRatio = Math.Clamp(initialArmorRatio, 0f, 1f);
            RefreshHardpointIndices();
            RecalculateArmorAndThermal(grantNewArmorDelta: false);
            int len = spec.Width * spec.Height;
            for (int idx = 0; idx < len; idx++)
            {
                _armor[idx] = _maxArmor[idx] * clampedArmorRatio;
            }
        }

        private void RecalculateArmorAndThermal(bool grantNewArmorDelta)
        {
            int w = Spec.Width;
            int h = Spec.Height;
            int len = w * h;
            var mask = Spec.Mask;

            Span<float> previousMax = len <= 256 ? stackalloc float[len] : new float[len];
            _maxArmor.AsSpan().CopyTo(previousMax);

            for (int idx = 0; idx < len; idx++)
            {
                if (!mask[idx])
                {
                    _maxArmor[idx] = 0f;
                    _armor[idx] = 0f;
                    _cellThermalMass[idx] = 1f;
                    _cellConductivity[idx] = 0f;
                    continue;
                }

                _maxArmor[idx] = Spec.BaseCellArmor;
                _cellThermalMass[idx] = Spec.BaseCellThermalMass * ThermalCapacitanceScale;
                _cellConductivity[idx] = Spec.HullConductivity * ThermalConductionScale;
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
                    int y = hp.Y + dy;
                    if ((uint)y >= (uint)h)
                    {
                        continue;
                    }
                    int row = y * w;
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        if ((uint)x < (uint)w && mask[row + x])
                        {
                            _maxArmor[row + x] += hp.ArmorBonus;
                        }
                    }
                }
            }

            for (int i = 0; i < Mounted.Count; i++)
            {
                var mod = Mounted[i];
                var hp = ResolveHardpoint(mod);
                if (hp is null)
                {
                    continue;
                }

                int activeCells = CountActiveCellsInHardpoint(hp);
                if (activeCells == 0)
                {
                    continue;
                }

                float tmShare = (mod.Spec.ThermalMass * ThermalCapacitanceScale) / activeCells;
                float armorShare = mod.Spec.ArmorBonus / activeCells;
                float modConductivity = mod.Spec.Conductivity * ThermalConductionScale;

                for (int dy = 0; dy < hp.Height; dy++)
                {
                    int y = hp.Y + dy;
                    if ((uint)y >= (uint)h)
                    {
                        continue;
                    }
                    int row = y * w;
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        int x = hp.X + dx;
                        if ((uint)x >= (uint)w || !mask[row + x])
                        {
                            continue;
                        }

                        int idx = row + x;
                        _cellThermalMass[idx] += tmShare;
                        _cellConductivity[idx] = MathF.Max(_cellConductivity[idx], modConductivity);
                        _maxArmor[idx] += armorShare;
                    }
                }
            }

            // Enforce strict per-cell ratio monotonicity unconditionally:
            // mounting/unmounting/swapping modules can NEVER raise a cell's armor ratio or exceed MaxArmor.
            for (int idx = 0; idx < len; idx++)
            {
                if (!mask[idx])
                {
                    continue;
                }
                float prevMax = previousMax[idx];
                float prevArm = _armor[idx];
                float prevRatio = prevMax > 1e-4f ? Math.Clamp(prevArm / prevMax, 0f, 1f) : 0f;
                float nextMax = _maxArmor[idx];
                if (nextMax < prevMax)
                {
                    _armor[idx] = prevRatio * nextMax;
                }
                else if (nextMax > prevMax)
                {
                    _armor[idx] = grantNewArmorDelta
                        ? prevRatio * nextMax
                        : MathF.Min(prevArm, nextMax);
                }
                else
                {
                    _armor[idx] = MathF.Min(prevArm, nextMax);
                }
            }
        }

        private int CountActiveCellsInHardpoint(HardpointSpec hp)
        {
            int w = Spec.Width;
            int h = Spec.Height;
            var mask = Spec.Mask;
            int count = 0;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                int y = hp.Y + dy;
                if ((uint)y >= (uint)h)
                {
                    continue;
                }
                int row = y * w;
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    if ((uint)x < (uint)w && mask[row + x])
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        private float GetHardpointAverageTemp(HardpointSpec hp)
        {
            int w = Spec.Width;
            int h = Spec.Height;
            var mask = Spec.Mask;
            float sum = 0f;
            int count = 0;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                int y = hp.Y + dy;
                if ((uint)y >= (uint)h)
                {
                    continue;
                }
                int row = y * w;
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    int x = hp.X + dx;
                    if ((uint)x < (uint)w && mask[row + x])
                    {
                        sum += _temperature[row + x];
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
                var hp = ResolveHardpoint(mod);
                if (hp is null)
                {
                    continue;
                }
                float avgTemp = GetHardpointAverageTemp(hp);
                mod.CurrentTemp = avgTemp;
                mod.CurrentPerformance = mod.Spec.Performance(avgTemp);
                if (mod.Spec.Kind == HardpointKind.Weapon)
                {
                    float releaseTemp = MathF.Max(
                        mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.5f,
                        mod.Spec.MaxTemp - WeaponLockoutDropCelsius);
                    if (mod.CurrentPerformance <= 0.05f)
                    {
                        mod.ThermalLocked = true;
                    }
                    else if (mod.ThermalLocked && avgTemp <= releaseTemp)
                    {
                        mod.ThermalLocked = false;
                    }
                }
                else
                {
                    mod.ThermalLocked = false;
                }
            }
        }
    }

    /// <summary>
    /// Zero-GC fixed-slot snapshot detector for combat hardpoint-strip module losses across Solo and MP.
    /// </summary>
    public sealed class HardpointLossTracker
    {
        public const int MaxSlots = 16;

        private readonly string?[] _prevMountedNames = new string?[MaxSlots];
        private string? _prevChassisId;
        private int _prevContenderId = -1;
        private bool _prevAlive;
        private bool _prevInPod;
        private bool _seeded;

        public void Reset()
        {
            Array.Clear(_prevMountedNames, 0, MaxSlots);
            _prevChassisId = null;
            _prevContenderId = -1;
            _prevAlive = false;
            _prevInPod = false;
            _seeded = false;
        }

        public bool Poll(ContenderState? contender, out string? moduleName, out string? hardpointId)
        {
            moduleName = null;
            hardpointId = null;

            if (contender is null || !contender.Alive || contender.IsInDropPod)
            {
                Reset();
                return false;
            }

            var grid = contender.Grid;
            var hardpoints = grid.Spec.Hardpoints;
            int count = Math.Min(hardpoints.Length, MaxSlots);

            bool resetNeeded = !_seeded
                || contender.Id != _prevContenderId
                || !_prevAlive
                || _prevInPod
                || !string.Equals(_prevChassisId, grid.Spec.Id, StringComparison.Ordinal);

            if (resetNeeded)
            {
                Array.Clear(_prevMountedNames, 0, MaxSlots);
                for (int i = 0; i < count; i++)
                {
                    _prevMountedNames[i] = grid.GetMountedOn(hardpoints[i].Id)?.Spec.Name;
                }
                _prevChassisId = grid.Spec.Id;
                _prevContenderId = contender.Id;
                _prevAlive = contender.Alive;
                _prevInPod = contender.IsInDropPod;
                _seeded = true;
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                var hp = hardpoints[i];
                var cur = grid.GetMountedOn(hp.Id);
                string? prevName = _prevMountedNames[i];
                if (cur is null && prevName is not null && !grid.IsHardpointOperational(hp))
                {
                    _prevMountedNames[i] = null;
                    moduleName = prevName;
                    hardpointId = hp.Id;
                    return true;
                }
                _prevMountedNames[i] = cur?.Spec.Name;
            }

            return false;
        }
    }
}
