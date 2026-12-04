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

    public readonly record struct RingContact(int Id, float X, float Z, bool Alive, float Y = 0f, float HalfHeight = 1f);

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

        public bool HasTargetLos { get; set; }
        public float LastKnownTargetX { get; set; }
        public float LastKnownTargetY { get; set; }
        public float LastKnownTargetZ { get; set; }
        public float TimeSinceLastSeen { get; set; } = float.PositiveInfinity;

        public bool HasNeutralAnchor { get; set; }
        public float NeutralAnchorX { get; set; }
        public float NeutralAnchorZ { get; set; }
        public float NeutralAnchorSafeRadius { get; set; }

        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public bool Alive => !Grid.IsDestroyed;
    }

    public sealed class SpectatorRing
    {
        public const float InitialRadius = 560f;
        public const float MinRadius = 85f;
        public const float GraceDuration = 30f;
        public const float ShrinkDuration = 360f;
        public const int DefaultSpectatorCount = 56;
        public const float TargetMemoryDuration = 4.0f;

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

        public void UpdateClearance(ReadOnlySpan<RingContact> contenders) =>
            UpdateClearance(contenders, 0f, null);

        public void UpdateClearance(
            ReadOnlySpan<RingContact> contenders,
            float dt,
            Func<SpectatorState, RingContact, bool>? hasLos)
        {
            _aliveById.Clear();
            for (int i = 0; i < contenders.Length; i++)
            {
                _aliveById[contenders[i].Id] = contenders[i].Alive;
            }

            Span<int> prevTargets = _spectators.Count <= 256
                ? stackalloc int[_spectators.Count]
                : new int[_spectators.Count];
            Span<float> prevTimesSinceSeen = _spectators.Count <= 256
                ? stackalloc float[_spectators.Count]
                : new float[_spectators.Count];

            // Keep Provoked lock while target is alive; reset Cleared to Neutral for clean re-evaluation.
            for (int i = 0; i < _spectators.Count; i++)
            {
                var spec = _spectators[i];
                prevTargets[i] = spec.TargetContenderId ?? -1;
                prevTimesSinceSeen[i] = spec.TimeSinceLastSeen;

                if (!spec.Alive)
                {
                    spec.TargetContenderId = null;
                    spec.HasTargetLos = false;
                    spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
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
                        spec.HasTargetLos = false;
                        spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
                    }
                    else
                    {
                        var contact = FindContact(contenders, spec.TargetContenderId.Value);
                        bool los = hasLos is null || hasLos(spec, contact);
                        if (los)
                        {
                            spec.HasTargetLos = true;
                            spec.LastKnownTargetX = contact.X;
                            spec.LastKnownTargetY = contact.Y;
                            spec.LastKnownTargetZ = contact.Z;
                            spec.TimeSinceLastSeen = 0f;
                        }
                        else
                        {
                            spec.HasTargetLos = false;
                            spec.TimeSinceLastSeen += dt;
                        }
                    }
                }
                else
                {
                    spec.Stance = SpectatorStance.Neutral;
                    spec.TargetContenderId = null;
                    spec.HasTargetLos = false;
                    spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
                }
            }

            // Assign Cleared spectators to contenders outside the Safe Circle, prioritizing spectators with LOS.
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
                int assigned = 0;

                // Pass 1: Spectators with direct LOS to the offender.
                while (assigned < allowedCleared)
                {
                    int bestIdx = -1;
                    float bestDistSq = float.PositiveInfinity;

                    for (int i = 0; i < _spectators.Count; i++)
                    {
                        var spec = _spectators[i];
                        if (!spec.Alive || spec.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }

                        if (hasLos is not null && !hasLos(spec, contender))
                        {
                            continue;
                        }

                        float dx = spec.X - contender.X;
                        float dz = spec.Z - contender.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < bestDistSq)
                        {
                            bestDistSq = d2;
                            bestIdx = i;
                        }
                    }

                    if (bestIdx < 0)
                    {
                        break;
                    }

                    var chosen = _spectators[bestIdx];
                    chosen.Stance = SpectatorStance.Cleared;
                    chosen.TargetContenderId = contender.Id;
                    chosen.HasTargetLos = true;
                    chosen.LastKnownTargetX = contender.X;
                    chosen.LastKnownTargetY = contender.Y;
                    chosen.LastKnownTargetZ = contender.Z;
                    chosen.TimeSinceLastSeen = 0f;
                    assigned++;
                }

                // Pass 2: If fewer than allowedCleared have LOS (e.g. offender ducked behind a ridge),
                // clear nearby spectators with recent memory or closest flanking interceptors so they maneuver over the ridge.
                while (assigned < allowedCleared && hasLos is not null)
                {
                    int bestIdx = -1;
                    float bestScore = float.PositiveInfinity;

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
                        bool hadTarget = prevTargets[i] == contender.Id;
                        bool hasMemory = hadTarget && prevTimesSinceSeen[i] < TargetMemoryDuration;
                        float score = hasMemory ? d2 * 0.2f : (hadTarget ? d2 * 0.35f : d2);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestIdx = i;
                        }
                    }

                    if (bestIdx < 0)
                    {
                        break;
                    }

                    var chosen = _spectators[bestIdx];
                    chosen.Stance = SpectatorStance.Cleared;
                    chosen.TargetContenderId = contender.Id;
                    chosen.HasTargetLos = false;
                    if (prevTargets[bestIdx] == contender.Id)
                    {
                        chosen.TimeSinceLastSeen = prevTimesSinceSeen[bestIdx] + dt;
                    }
                    else
                    {
                        float dirX = distFromCenter > 1e-3f ? contender.X / distFromCenter : 1f;
                        float dirZ = distFromCenter > 1e-3f ? contender.Z / distFromCenter : 0f;
                        float boundaryRadius = SafeRadius + 6f;
                        chosen.LastKnownTargetX = dirX * boundaryRadius;
                        chosen.LastKnownTargetY = chosen.Y;
                        chosen.LastKnownTargetZ = dirZ * boundaryRadius;
                        chosen.TimeSinceLastSeen = TargetMemoryDuration;
                    }
                    assigned++;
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

                // Only ostentatious Tourists orbit continuously in plain sight;
                // Patrons and Exemplars hold their chosen high-ground / ambush positions.
                if (spec.Tier == SpectatorTier.Tourist)
                {
                    spec.RingAngle += 0.02f * dt;
                }
            }
        }

        public (float X, float Z) GetPerimeterSlot(SpectatorState spec)
        {
            float r = SafeRadius + spec.RingOffset;
            return (MathF.Cos(spec.RingAngle) * r, MathF.Sin(spec.RingAngle) * r);
        }

        public (float X, float Z) GetNeutralGoal(
            SpectatorState spec,
            TerrainField? terrain,
            IReadOnlyList<ArenaBoxSpec>? coverBoxes)
        {
            if (spec.Tier == SpectatorTier.Tourist || terrain is null)
            {
                return GetPerimeterSlot(spec);
            }

            if (spec.HasNeutralAnchor && MathF.Abs(SafeRadius - spec.NeutralAnchorSafeRadius) < 8f)
            {
                return (spec.NeutralAnchorX, spec.NeutralAnchorZ);
            }

            float bestX = MathF.Cos(spec.RingAngle) * (SafeRadius + spec.RingOffset);
            float bestZ = MathF.Sin(spec.RingAngle) * (SafeRadius + spec.RingOffset);
            float bestScore = float.NegativeInfinity;
            float maxBound = TerrainField.HalfExtent - 18f;

            for (int ai = -3; ai <= 3; ai++)
            {
                float angle = spec.RingAngle + ai * 0.075f;
                float cosA = MathF.Cos(angle);
                float sinA = MathF.Sin(angle);

                for (int ri = 0; ri < 3; ri++)
                {
                    float r = SafeRadius + 18f + ri * 26f;
                    float cx = Math.Clamp(cosA * r, -maxBound, maxBound);
                    float cz = Math.Clamp(sinA * r, -maxBound, maxBound);

                    float distLen = MathF.Sqrt(cx * cx + cz * cz);
                    float inX = distLen > 1f ? -cx / distLen : 0f;
                    float inZ = distLen > 1f ? -cz / distLen : -1f;

                    float hHere = terrain.SampleHeight(cx, cz);
                    float hInward = terrain.SampleHeight(cx + inX * 26f, cz + inZ * 26f);

                    float score;
                    if (spec.Tier == SpectatorTier.Patron)
                    {
                        // Patrons claim elevated vantage points overlooking the arena interior
                        score = hHere * 2.0f + MathF.Max(0f, hHere - hInward) * 1.1f;
                    }
                    else
                    {
                        // Exemplars seek reverse-slope / low-profile / cover-adjacent ambush spots
                        float reverseSlope = MathF.Max(0f, hInward - hHere) * 3.0f;
                        float lowProfile = -hHere * 0.8f;
                        float coverBonus = 0f;
                        if (coverBoxes is not null)
                        {
                            for (int b = 0; b < coverBoxes.Count; b++)
                            {
                                var box = coverBoxes[b];
                                float bx = box.X - cx;
                                float bz = box.Z - cz;
                                float bDist2 = bx * bx + bz * bz;
                                if (bDist2 < 28f * 28f && bDist2 > 4f * 4f)
                                {
                                    // Prefer cover standing between the exemplar and the interior
                                    float forwardDot = bx * inX + bz * inZ;
                                    if (forwardDot > 2f)
                                    {
                                        coverBonus = 14f;
                                        break;
                                    }
                                }
                            }
                        }
                        score = reverseSlope + lowProfile + coverBonus;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestX = cx;
                        bestZ = cz;
                    }
                }
            }

            spec.NeutralAnchorX = bestX;
            spec.NeutralAnchorZ = bestZ;
            spec.NeutralAnchorSafeRadius = SafeRadius;
            spec.HasNeutralAnchor = true;
            return (bestX, bestZ);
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
                    int count = rng.Next(1, 3);
                    for (int i = 0; i < count; i++)
                    {
                        drops.Add(Catalog.ImperialModules[rng.Next(Catalog.ImperialModules.Count)]);
                    }
                    break;
                }
                case SpectatorTier.Patron:
                {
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
                    if (rng.NextDouble() < 0.4)
                    {
                        drops.Add(Catalog.WeldedPlate);
                    }
                    break;
                }
            }
            return drops;
        }

        private static RingContact FindContact(ReadOnlySpan<RingContact> contenders, int id)
        {
            for (int i = 0; i < contenders.Length; i++)
            {
                if (contenders[i].Id == id)
                {
                    return contenders[i];
                }
            }
            return default;
        }

        private void SpawnRing(Random rng, int count)
        {
            int touristCount = (int)MathF.Round(count * 0.45f);
            int patronCount = (int)MathF.Round(count * 0.35f);

            var tiers = new List<SpectatorTier>(count);
            for (int i = 0; i < count; i++)
            {
                if (i < touristCount) tiers.Add(SpectatorTier.Tourist);
                else if (i < touristCount + patronCount) tiers.Add(SpectatorTier.Patron);
                else tiers.Add(SpectatorTier.Exemplar);
            }

            for (int i = tiers.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (tiers[i], tiers[j]) = (tiers[j], tiers[i]);
            }

            for (int i = 0; i < count; i++)
            {
                float angle = (i / (float)count) * MathF.Tau;
                float ringOffset = 25f + (float)rng.NextDouble() * 50f;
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
                        maxSpeed: 18f,
                        preferredRange: 95f);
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
                        maxSpeed: 26f,
                        preferredRange: 82f);
                }
                default: // Exemplar
                {
                    var exemplarSpec = Catalog.Raptor with
                    {
                        Id = "exemplar_frame",
                        Name = "Exemplar Frame",
                        BaseCellArmor = 22f,
                        MassKg = 1150f,
                        BaseThrust = 26000f,
                        BaseTurnRate = 6.2f,
                        MaxSpeed = 40f,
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
                        radarSignature: 0.18f,
                        aimSpreadRad: 0.006f,
                        maxSpeed: 40f,
                        preferredRange: 58f);
                }
            }
        }
    }
}
