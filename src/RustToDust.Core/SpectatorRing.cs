using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum SpectatorTier
    {
        Tourist,
        Patron,
        Exemplar
    }

    public enum SpectatorStance
    {
        Neutral,
        Cleared,
        Provoked
    }

    public readonly record struct RingContact(int Id, float X, float Z, bool Alive);

    public sealed class SpectatorState
    {
        public SpectatorState(
            int id,
            SpectatorTier tier,
            ChassisGrid grid,
            float ringAngle,
            float ringOffset,
            float radarSignature,
            float aimSpreadRad,
            float maxSpeed,
            float preferredRange)
        {
            Id = id;
            Tier = tier;
            Grid = grid;
            RingAngle = ringAngle;
            RingOffset = ringOffset;
            RadarSignature = radarSignature;
            AimSpreadRad = aimSpreadRad;
            MaxSpeed = maxSpeed;
            PreferredRange = preferredRange;
        }

        public int Id { get; }
        public SpectatorTier Tier { get; }
        public ChassisGrid Grid { get; }
        public float RingAngle { get; set; }
        public float RingOffset { get; }
        public float RadarSignature { get; }
        public float AimSpreadRad { get; }
        public float MaxSpeed { get; }
        public float PreferredRange { get; }

        public SpectatorStance Stance { get; set; } = SpectatorStance.Neutral;
        public int? TargetContenderId { get; set; }
        public bool BroadcastWakeupEmitted { get; set; }

        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public bool Alive => !Grid.IsDestroyed;
    }

    public sealed class SpectatorRing
    {
        public const float InitialRadius = 150f;
        public const float MinRadius = 35f;
        public const float GraceDuration = 20f;
        public const float ShrinkDuration = 240f;
        public const int DefaultSpectatorCount = 40;

        private readonly List<SpectatorState> _spectators = new();
        private readonly Dictionary<int, bool> _aliveById = new();

        public SpectatorRing(int seed = 1337, int count = DefaultSpectatorCount)
        {
            var rng = new Random(seed);
            SafeRadius = InitialRadius;
            SpawnRing(rng, count);
        }

        public float SafeRadius { get; private set; }
        public IReadOnlyList<SpectatorState> Spectators => _spectators;

        public void UpdateSafeRadius(float matchTime)
        {
            if (matchTime <= GraceDuration)
            {
                SafeRadius = InitialRadius;
                return;
            }

            float t = Math.Clamp((matchTime - GraceDuration) / ShrinkDuration, 0f, 1f);
            SafeRadius = InitialRadius + (MinRadius - InitialRadius) * t;
        }

        public void UpdateClearance(ReadOnlySpan<RingContact> contenders)
        {
            _aliveById.Clear();
            for (int i = 0; i < contenders.Length; i++)
            {
                _aliveById[contenders[i].Id] = contenders[i].Alive;
            }

            // Keep Provoked lock while target is alive; reset Cleared to Neutral for clean re-evaluation.
            for (int i = 0; i < _spectators.Count; i++)
            {
                var spec = _spectators[i];
                if (!spec.Alive)
                {
                    spec.TargetContenderId = null;
                    continue;
                }

                if (spec.Stance == SpectatorStance.Provoked)
                {
                    if (!spec.TargetContenderId.HasValue ||
                        !_aliveById.TryGetValue(spec.TargetContenderId.Value, out bool alive) ||
                        !alive)
                    {
                        spec.Stance = SpectatorStance.Neutral;
                        spec.TargetContenderId = null;
                    }
                }
                else
                {
                    spec.Stance = SpectatorStance.Neutral;
                    spec.TargetContenderId = null;
                }
            }

            // Assign Cleared spectators to contenders outside the Safe Circle.
            for (int c = 0; c < contenders.Length; c++)
            {
                var contender = contenders[c];
                if (!contender.Alive)
                {
                    continue;
                }

                float distFromCenter = MathF.Sqrt(contender.X * contender.X + contender.Z * contender.Z);
                float outsideDist = MathF.Max(0f, distFromCenter - SafeRadius);
                if (outsideDist <= 0f)
                {
                    continue;
                }

                int allowedCleared = Math.Min(8, 1 + (int)(outsideDist / 12f));

                for (int k = 0; k < allowedCleared; k++)
                {
                    SpectatorState? nearest = null;
                    float bestDistSq = float.PositiveInfinity;

                    for (int i = 0; i < _spectators.Count; i++)
                    {
                        var spec = _spectators[i];
                        if (!spec.Alive || spec.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }

                        float dx = spec.X - contender.X;
                        float dz = spec.Z - contender.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < bestDistSq)
                        {
                            bestDistSq = d2;
                            nearest = spec;
                        }
                    }

                    if (nearest is null)
                    {
                        break;
                    }

                    nearest.Stance = SpectatorStance.Cleared;
                    nearest.TargetContenderId = contender.Id;
                }
            }
        }

        public bool OnSpectatorDamaged(SpectatorState spectator, int attackerContenderId)
        {
            if (!spectator.Alive)
            {
                return false;
            }

            if (spectator.Stance == SpectatorStance.Neutral || spectator.Stance == SpectatorStance.Cleared)
            {
                spectator.Stance = SpectatorStance.Provoked;
                spectator.TargetContenderId = attackerContenderId;
                return true;
            }

            return false;
        }

        public void AdvancePerimeterOrbits(float dt)
        {
            for (int i = 0; i < _spectators.Count; i++)
            {
                var spec = _spectators[i];
                if (!spec.Alive || spec.Stance != SpectatorStance.Neutral)
                {
                    continue;
                }

                float angularSpeed = spec.Tier == SpectatorTier.Exemplar ? 0.045f : 0.02f;
                spec.RingAngle += angularSpeed * dt;
            }
        }

        public (float X, float Z) GetPerimeterSlot(SpectatorState spec)
        {
            float r = SafeRadius + spec.RingOffset;
            return (MathF.Cos(spec.RingAngle) * r, MathF.Sin(spec.RingAngle) * r);
        }

        public int CountClearedFor(int contenderId)
        {
            int count = 0;
            for (int i = 0; i < _spectators.Count; i++)
            {
                var s = _spectators[i];
                if (s.Alive && s.Stance == SpectatorStance.Cleared && s.TargetContenderId == contenderId)
                {
                    count++;
                }
            }
            return count;
        }

        public int CountProvokedFor(int contenderId)
        {
            int count = 0;
            for (int i = 0; i < _spectators.Count; i++)
            {
                var s = _spectators[i];
                if (s.Alive && s.Stance == SpectatorStance.Provoked && s.TargetContenderId == contenderId)
                {
                    count++;
                }
            }
            return count;
        }

        public static List<ModuleSpec> RollSalvageDrops(SpectatorState spec, Random rng)
        {
            var drops = new List<ModuleSpec>();
            switch (spec.Tier)
            {
                case SpectatorTier.Tourist:
                {
                    // Guaranteed 1-2 Imperial high-end modules
                    int count = rng.Next(1, 3);
                    for (int i = 0; i < count; i++)
                    {
                        drops.Add(Catalog.ImperialModules[rng.Next(Catalog.ImperialModules.Count)]);
                    }
                    break;
                }
                case SpectatorTier.Patron:
                {
                    // Mixed salvage: 1 module (50% imperial, 50% human upgraded)
                    if (rng.NextDouble() < 0.5)
                    {
                        drops.Add(Catalog.ImperialModules[rng.Next(Catalog.ImperialModules.Count)]);
                    }
                    else
                    {
                        drops.Add(Catalog.HumanModules[rng.Next(Catalog.HumanModules.Count)]);
                    }
                    break;
                }
                case SpectatorTier.Exemplar:
                {
                    // Minimal/no high-end loot: only an occasional modest scrap trophy (never IsImperial)
                    if (rng.NextDouble() < 0.4)
                    {
                        drops.Add(Catalog.WeldedPlate);
                    }
                    break;
                }
            }
            return drops;
        }

        private void SpawnRing(Random rng, int count)
        {
            // ~45% Tourists, ~35% Patrons, ~20% Exemplars
            int touristCount = (int)MathF.Round(count * 0.45f);
            int patronCount = (int)MathF.Round(count * 0.35f);

            var tiers = new List<SpectatorTier>(count);
            for (int i = 0; i < count; i++)
            {
                if (i < touristCount) tiers.Add(SpectatorTier.Tourist);
                else if (i < touristCount + patronCount) tiers.Add(SpectatorTier.Patron);
                else tiers.Add(SpectatorTier.Exemplar);
            }

            // Deterministic shuffle so tiers are evenly distributed around the perimeter
            for (int i = tiers.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (tiers[i], tiers[j]) = (tiers[j], tiers[i]);
            }

            for (int i = 0; i < count; i++)
            {
                float angle = (i / (float)count) * MathF.Tau;
                float ringOffset = 10f + (float)rng.NextDouble() * 16f;
                var tier = tiers[i];

                var spec = CreateSpectator(1000 + i, tier, angle, ringOffset);
                (float px, float pz) = GetPerimeterSlot(spec);
                spec.X = px;
                spec.Y = spec.Grid.Spec.HalfHeight + 0.1f;
                spec.Z = pz;
                spec.Yaw = MathF.Atan2(-px, -pz);
                _spectators.Add(spec);
            }
        }

        private static void MountRequired(ChassisGrid grid, ModuleSpec mod, string hardpointId)
        {
            if (!grid.TryMount(mod, hardpointId))
            {
                throw new InvalidOperationException(
                    $"Failed to mount '{mod.Id}' onto '{grid.Spec.Id}.{hardpointId}'.");
            }
        }

        private static SpectatorState CreateSpectator(int id, SpectatorTier tier, float angle, float ringOffset)
        {
            switch (tier)
            {
                case SpectatorTier.Tourist:
                {
                    var grid = new ChassisGrid(Catalog.Paladin);
                    MountRequired(grid, Catalog.GildedLance, "wpn_larm");
                    MountRequired(grid, Catalog.TouringPlasma, "wpn_lsh");
                    MountRequired(grid, Catalog.NobleCore, "eng_core");
                    MountRequired(grid, Catalog.GoldRadiator, "rad_l");
                    MountRequired(grid, Catalog.GildedPlate, "arm_collar");
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: 1.0f,
                        aimSpreadRad: 0.14f,
                        maxSpeed: 16f,
                        preferredRange: 42f);
                }
                case SpectatorTier.Patron:
                {
                    var grid = new ChassisGrid(Catalog.Raptor);
                    MountRequired(grid, Catalog.Autocannon, "wpn_larm");
                    MountRequired(grid, Catalog.Flak, "wpn_rarm");
                    MountRequired(grid, Catalog.TurboCore, "eng_chest");
                    MountRequired(grid, Catalog.CopperRad, "rad_lsh");
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: 0.6f,
                        aimSpreadRad: 0.055f,
                        maxSpeed: 24f,
                        preferredRange: 36f);
                }
                default: // Exemplar
                {
                    // Lightly armored, lethal precision, blazing speed
                    var exemplarSpec = Catalog.Raptor with
                    {
                        Id = "exemplar_frame",
                        Name = "Exemplar Frame",
                        BaseCellArmor = 22f,
                        MassKg = 1150f,
                        BaseThrust = 26000f,
                        BaseTurnRate = 6.2f,
                        MaxSpeed = 38f,
                        HalfWidth = 0.8f,
                        HalfHeight = 1.55f,
                        HalfLength = 0.8f
                    };
                    var grid = new ChassisGrid(exemplarSpec);
                    MountRequired(grid, Catalog.GildedLance, "wpn_rarm");
                    MountRequired(grid, Catalog.TouringPlasma, "wpn_larm");
                    MountRequired(grid, Catalog.NobleCore, "eng_chest");
                    MountRequired(grid, Catalog.GoldRadiator, "rad_lsh");
                    MountRequired(grid, Catalog.GoldRadiator, "rad_rsh");
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: 0.22f,
                        aimSpreadRad: 0.006f,
                        maxSpeed: 38f,
                        preferredRange: 24f);
                }
            }
        }
    }
}
