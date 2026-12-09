using System;
using System.Collections.Generic;
using System.Numerics;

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

    public readonly record struct RingContact(int Id, float X, float Z, bool Alive, float Y = 0f, float HalfHeight = 1f, float RideHeight = 1f);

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

        public float PrevX { get; set; }
        public float PrevY { get; set; }
        public float PrevZ { get; set; }
        public float PrevRotX { get; set; }
        public float PrevRotY { get; set; }
        public float PrevRotZ { get; set; }
        public float PrevRotW { get; set; } = 1f;
        public float CurrRotX { get; set; }
        public float CurrRotY { get; set; }
        public float CurrRotZ { get; set; }
        public float CurrRotW { get; set; } = 1f;
        public float VelX { get; set; }
        public float VelY { get; set; }
        public float VelZ { get; set; }

        public PhysicalAimTracker AimTracker;
        public float DynamicAimSpreadRad { get; set; } = 0.012f;
        public float AimX { get; set; }
        public float AimY { get; set; }
        public float AimZ { get; set; }
        public bool FireCmd { get; set; }

        public bool Alive => !Grid.IsDestroyed;

        public void SnapPreviousPose()
        {
            PrevX = X;
            PrevY = Y;
            PrevZ = Z;
            PrevRotX = CurrRotX;
            PrevRotY = CurrRotY;
            PrevRotZ = CurrRotZ;
            PrevRotW = CurrRotW;
        }

        public void ResetAimTracker(float yaw)
        {
            AimTracker.Reset(yaw);
            DynamicAimSpreadRad = AimTracker.DynamicSpreadRad;
            AimX = X + MathF.Sin(yaw) * 25f;
            AimY = Y;
            AimZ = Z + MathF.Cos(yaw) * 25f;
            FireCmd = false;
        }
    }

    public sealed class SpectatorRing
    {
        public const float InitialRadius = 560f;
        public const float MinRadius = 85f;
        public const float GraceDuration = 45f;
        public const float ShrinkDuration = 360f;
        public const int DefaultSpectatorCount = 56;
        public const float TargetMemoryDuration = 4.0f;

        private struct ContenderAwareness
        {
            public bool HasKnownPos;
            public float LastKnownX;
            public float LastKnownY;
            public float LastKnownZ;
            public float TimeSinceSeen;
        }

        private readonly List<SpectatorState> _spectators = new();
        private readonly ContenderAwareness[] _awarenessByContender = new ContenderAwareness[MatchState.ContenderCount];

        public SpectatorRing(
            int seed = 1337,
            int count = DefaultSpectatorCount,
            float initialRadius = InitialRadius,
            float minRadius = MinRadius,
            float arenaHalfExtent = TerrainField.HalfExtent)
        {
            var rng = new Random(seed);
            StartRadius = initialRadius;
            EndRadius = minRadius;
            ArenaHalfExtent = arenaHalfExtent;
            SafeRadius = StartRadius;
            for (int i = 0; i < _awarenessByContender.Length; i++)
            {
                _awarenessByContender[i].TimeSinceSeen = TargetMemoryDuration + 1f;
            }
            SpawnRing(rng, count);
        }

        public float StartRadius { get; }
        public float EndRadius { get; }
        public float ArenaHalfExtent { get; }
        public float SafeRadius { get; private set; }
        public IReadOnlyList<SpectatorState> Spectators => _spectators;

        public void SetReplicatedSafeRadius(float radius) => SafeRadius = radius;

        public void UpdateSafeRadius(float matchTime)
        {
            if (matchTime <= GraceDuration)
            {
                SafeRadius = StartRadius;
                return;
            }

            float t = Math.Clamp((matchTime - GraceDuration) / ShrinkDuration, 0f, 1f);
            SafeRadius = StartRadius + (EndRadius - StartRadius) * t;
        }

        public void UpdateClearance(ReadOnlySpan<RingContact> contenders) =>
            UpdateClearance(contenders, 0f, null);

        public void UpdateClearance(
            ReadOnlySpan<RingContact> contenders,
            float dt,
            Func<SpectatorState, RingContact, bool>? hasLos,
            int tickIndex = -1)
        {
            int specCount = _spectators.Count;
            int cacheLen = contenders.Length * specCount;
            Span<sbyte> losCache = cacheLen <= 2048 ? stackalloc sbyte[cacheLen] : new sbyte[cacheLen];
            losCache.Clear();

            bool CheckLosCached(Span<sbyte> cache, int cIdx, int sIdx, in RingContact contact)
            {
                if (hasLos is null)
                {
                    return true;
                }
                int k = cIdx * specCount + sIdx;
                sbyte cached = cache[k];
                if (cached != 0)
                {
                    return cached > 0;
                }
                bool res = hasLos(_spectators[sIdx], contact);
                cache[k] = res ? (sbyte)1 : (sbyte)-1;
                return res;
            }

            // Step 1: Update per-contender ring awareness ONLY from spectators with live LOS.
            for (int c = 0; c < contenders.Length; c++)
            {
                var contender = contenders[c];
                if ((uint)contender.Id >= (uint)_awarenessByContender.Length)
                {
                    continue;
                }
                ref var aw = ref _awarenessByContender[contender.Id];
                if (!contender.Alive || ComputeOutsideDist(contender) <= 0f)
                {
                    aw.HasKnownPos = false;
                    aw.TimeSinceSeen = TargetMemoryDuration + 1f;
                    continue;
                }

                aw.TimeSinceSeen += dt;
                for (int i = 0; i < specCount; i++)
                {
                    var spec = _spectators[i];
                    if (!spec.Alive)
                    {
                        continue;
                    }

                    if (CheckLosCached(losCache, c, i, in contender))
                    {
                        aw.HasKnownPos = true;
                        aw.LastKnownX = contender.X;
                        aw.LastKnownY = contender.Y;
                        aw.LastKnownZ = contender.Z;
                        aw.TimeSinceSeen = 0f;
                        break;
                    }
                }
            }

            // Step 2: Maintain existing Provoked and Cleared assignments sticky while target is valid.
            for (int i = 0; i < specCount; i++)
            {
                var spec = _spectators[i];
                if (!spec.Alive)
                {
                    ResetToNeutral(spec);
                    continue;
                }

                if (spec.Stance == SpectatorStance.Provoked)
                {
                    if (!spec.TargetContenderId.HasValue ||
                        !TryFindAliveContact(contenders, spec.TargetContenderId.Value, out var contact, out int cIdx))
                    {
                        ResetToNeutral(spec);
                    }
                    else
                    {
                        UpdateWatcherTracking(spec, contact, dt, CheckLosCached(losCache, cIdx, i, in contact));
                    }
                }
                else if (spec.Stance == SpectatorStance.Cleared)
                {
                    if (!spec.TargetContenderId.HasValue ||
                        !TryFindAliveContact(contenders, spec.TargetContenderId.Value, out var contact, out int cIdx) ||
                        ComputeOutsideDist(contact) <= 0f)
                    {
                        ResetToNeutral(spec);
                    }
                    else
                    {
                        UpdateWatcherTracking(spec, contact, dt, CheckLosCached(losCache, cIdx, i, in contact));
                    }
                }
                else
                {
                    spec.TargetContenderId = null;
                    spec.HasTargetLos = false;
                    spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
                }
            }

            // Step 3: Balance Cleared assignments per outside contender without reading occluded coords.
            for (int c = 0; c < contenders.Length; c++)
            {
                var contender = contenders[c];
                if (!contender.Alive)
                {
                    continue;
                }

                float outsideDist = ComputeOutsideDist(contender);
                if (outsideDist <= 0f)
                {
                    continue;
                }

                int allowedCleared = Math.Min(8, 1 + (int)(outsideDist / 12f));
                int currentCleared = CountClearedFor(contender.Id);

                // Drop excess if outsideDist shrank (prefer dropping stale no-LOS watchers first).
                while (currentCleared > allowedCleared)
                {
                    int dropIdx = FindExcessClearedToDrop(contender.Id);
                    if (dropIdx < 0)
                    {
                        break;
                    }
                    ResetToNeutral(_spectators[dropIdx]);
                    currentCleared--;
                }

                // If full with a stale expired no-LOS watcher while a Neutral watcher has live LOS, rotate one slot.
                if (currentCleared == allowedCleared && hasLos is not null)
                {
                    bool anyNeutralLos = false;
                    for (int i = 0; i < specCount; i++)
                    {
                        var spec = _spectators[i];
                        if (spec.Alive && spec.Stance == SpectatorStance.Neutral && CheckLosCached(losCache, c, i, in contender))
                        {
                            anyNeutralLos = true;
                            break;
                        }
                    }
                    if (anyNeutralLos)
                    {
                        int staleIdx = FindStaleNoLosCleared(contender.Id);
                        if (staleIdx >= 0)
                        {
                            ResetToNeutral(_spectators[staleIdx]);
                            currentCleared--;
                        }
                    }
                }

                // Pass 1: Spectators with direct live LOS to the offender (nearest open-LOS watcher first).
                while (currentCleared < allowedCleared)
                {
                    int bestIdx = -1;
                    float bestDistSq = float.PositiveInfinity;

                    for (int i = 0; i < specCount; i++)
                    {
                        var spec = _spectators[i];
                        if (!spec.Alive || spec.Stance != SpectatorStance.Neutral)
                        {
                            continue;
                        }

                        float dx = spec.X - contender.X;
                        float dz = spec.Z - contender.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 >= bestDistSq)
                        {
                            continue;
                        }

                        if (!CheckLosCached(losCache, c, i, in contender))
                        {
                            continue;
                        }

                        bestDistSq = d2;
                        bestIdx = i;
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
                    currentCleared++;
                }

                // Pass 2: Reinforce from already-observed LastKnownPos ONLY (never read live occluded contender.X/Z).
                if (currentCleared < allowedCleared &&
                    hasLos is not null &&
                    (uint)contender.Id < (uint)_awarenessByContender.Length &&
                    _awarenessByContender[contender.Id].HasKnownPos)
                {
                    ref readonly var aw = ref _awarenessByContender[contender.Id];
                    const float maxPass2RadiusSq = 240f * 240f;
                    while (currentCleared < allowedCleared)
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

                            float dx = spec.X - aw.LastKnownX;
                            float dz = spec.Z - aw.LastKnownZ;
                            float d2 = dx * dx + dz * dz;
                            if (d2 <= maxPass2RadiusSq && d2 < bestDistSq)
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
                        chosen.HasTargetLos = false;
                        chosen.LastKnownTargetX = aw.LastKnownX;
                        chosen.LastKnownTargetY = aw.LastKnownY;
                        chosen.LastKnownTargetZ = aw.LastKnownZ;
                        chosen.TimeSinceLastSeen = aw.TimeSinceSeen;
                        currentCleared++;
                    }
                }
            }
        }

        public bool OnSpectatorDamaged(
            SpectatorState spectator,
            int attackerContenderId,
            float? incomingDirX = null,
            float? incomingDirZ = null)
        {
            if (!spectator.Alive)
            {
                return false;
            }

            if (spectator.Stance == SpectatorStance.Neutral || spectator.Stance == SpectatorStance.Cleared)
            {
                bool sameTargetWithFreshMemory = spectator.TargetContenderId == attackerContenderId &&
                    (spectator.HasTargetLos || spectator.TimeSinceLastSeen < TargetMemoryDuration);

                spectator.Stance = SpectatorStance.Provoked;
                spectator.TargetContenderId = attackerContenderId;

                if (!sameTargetWithFreshMemory)
                {
                    spectator.HasTargetLos = false;
                    if ((uint)attackerContenderId < (uint)_awarenessByContender.Length &&
                        _awarenessByContender[attackerContenderId].HasKnownPos &&
                        _awarenessByContender[attackerContenderId].TimeSinceSeen < TargetMemoryDuration)
                    {
                        ref readonly var aw = ref _awarenessByContender[attackerContenderId];
                        spectator.LastKnownTargetX = aw.LastKnownX;
                        spectator.LastKnownTargetY = aw.LastKnownY;
                        spectator.LastKnownTargetZ = aw.LastKnownZ;
                        spectator.TimeSinceLastSeen = aw.TimeSinceSeen;
                    }
                    else if (incomingDirX.HasValue && incomingDirZ.HasValue)
                    {
                        float dLen = MathF.Sqrt(incomingDirX.Value * incomingDirX.Value + incomingDirZ.Value * incomingDirZ.Value);
                        float nx = dLen > 1e-4f ? incomingDirX.Value / dLen : MathF.Sin(spectator.Yaw);
                        float nz = dLen > 1e-4f ? incomingDirZ.Value / dLen : MathF.Cos(spectator.Yaw);
                        spectator.LastKnownTargetX = spectator.X + nx * 60f;
                        spectator.LastKnownTargetY = spectator.Y;
                        spectator.LastKnownTargetZ = spectator.Z + nz * 60f;
                        spectator.TimeSinceLastSeen = 0.5f;
                    }
                    else
                    {
                        spectator.LastKnownTargetX = spectator.X + MathF.Sin(spectator.Yaw) * 40f;
                        spectator.LastKnownTargetY = spectator.Y;
                        spectator.LastKnownTargetZ = spectator.Z + MathF.Cos(spectator.Yaw) * 40f;
                        spectator.TimeSinceLastSeen = TargetMemoryDuration;
                    }
                }
                return true;
            }

            return false;
        }

        private float ComputeOutsideDist(in RingContact contact)
        {
            float distFromCenter = MathF.Sqrt(contact.X * contact.X + contact.Z * contact.Z);
            return MathF.Max(0f, distFromCenter - SafeRadius);
        }

        private static void ResetToNeutral(SpectatorState spec)
        {
            spec.Stance = SpectatorStance.Neutral;
            spec.TargetContenderId = null;
            spec.HasTargetLos = false;
            spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
        }

        private static void UpdateWatcherTracking(
            SpectatorState spec,
            in RingContact contact,
            float dt,
            bool los)
        {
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

        private static bool TryFindAliveContact(ReadOnlySpan<RingContact> contenders, int id, out RingContact contact, out int contactIdx)
        {
            for (int i = 0; i < contenders.Length; i++)
            {
                if (contenders[i].Id == id && contenders[i].Alive)
                {
                    contact = contenders[i];
                    contactIdx = i;
                    return true;
                }
            }
            contact = default;
            contactIdx = -1;
            return false;
        }

        private int FindExcessClearedToDrop(int contenderId)
        {
            int bestIdx = -1;
            bool bestNoLos = false;
            float bestAge = -1f;
            float bestDistSq = -1f;

            for (int i = 0; i < _spectators.Count; i++)
            {
                var spec = _spectators[i];
                if (!spec.Alive || spec.Stance != SpectatorStance.Cleared || spec.TargetContenderId != contenderId)
                {
                    continue;
                }

                bool noLos = !spec.HasTargetLos;
                float age = spec.TimeSinceLastSeen;
                float dx = spec.X - spec.LastKnownTargetX;
                float dz = spec.Z - spec.LastKnownTargetZ;
                float d2 = dx * dx + dz * dz;

                if (bestIdx < 0 ||
                    (noLos && !bestNoLos) ||
                    (noLos == bestNoLos && (age > bestAge + 1e-4f || (MathF.Abs(age - bestAge) <= 1e-4f && d2 > bestDistSq))))
                {
                    bestIdx = i;
                    bestNoLos = noLos;
                    bestAge = age;
                    bestDistSq = d2;
                }
            }

            return bestIdx;
        }

        private int FindStaleNoLosCleared(int contenderId)
        {
            int bestIdx = -1;
            float bestAge = TargetMemoryDuration;
            for (int i = 0; i < _spectators.Count; i++)
            {
                var spec = _spectators[i];
                if (spec.Alive &&
                    spec.Stance == SpectatorStance.Cleared &&
                    spec.TargetContenderId == contenderId &&
                    !spec.HasTargetLos &&
                    spec.TimeSinceLastSeen >= bestAge)
                {
                    bestAge = spec.TimeSinceLastSeen;
                    bestIdx = i;
                }
            }
            return bestIdx;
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
            IReadOnlyList<ArenaBoxSpec>? coverBoxes,
            SionMapData? sionMap = null,
            SionCityDestructionState? sionCity = null)
        {
            if (spec.Tier == SpectatorTier.Tourist && sionMap is null && sionCity is null)
            {
                return GetPerimeterSlot(spec);
            }
            if (terrain is null)
            {
                return GetPerimeterSlot(spec);
            }

            bool IsBlocked(float bx, float bz, float bpad) =>
                sionCity is not null
                    ? sionCity.IsSolidBuildingAtXz(bx, bz, bpad)
                    : (sionMap is not null && sionMap.IsInsideAnyBuildingXz(bx, bz, bpad));

            if (spec.Tier == SpectatorTier.Tourist)
            {
                // On Sion, keep Tourist perimeter slots clear of standing buildings as the ring moves
                var (px, pz) = GetPerimeterSlot(spec);
                float maxB = ArenaHalfExtent - 18f;
                px = Math.Clamp(px, -maxB, maxB);
                pz = Math.Clamp(pz, -maxB, maxB);
                if (!IsBlocked(px, pz, 4.0f))
                {
                    return (px, pz);
                }
                for (int rStep = 0; rStep <= 10; rStep++)
                {
                    float rr = SafeRadius + spec.RingOffset + rStep * 12f;
                    for (int aSign = -1; aSign <= 1; aSign += 2)
                    {
                        float ang = spec.RingAngle + aSign * (rStep + 1) * 0.03f;
                        float cx = Math.Clamp(MathF.Cos(ang) * rr, -maxB, maxB);
                        float cz = Math.Clamp(MathF.Sin(ang) * rr, -maxB, maxB);
                        if (!IsBlocked(cx, cz, 4.0f))
                        {
                            return (cx, cz);
                        }
                    }
                }
                return !IsBlocked(spec.X, spec.Z, 2.0f) ? (spec.X, spec.Z) : (px, pz);
            }

            if (spec.HasNeutralAnchor && MathF.Abs(SafeRadius - spec.NeutralAnchorSafeRadius) < 8f)
            {
                return (spec.NeutralAnchorX, spec.NeutralAnchorZ);
            }

            float bestX = MathF.Cos(spec.RingAngle) * (SafeRadius + spec.RingOffset);
            float bestZ = MathF.Sin(spec.RingAngle) * (SafeRadius + spec.RingOffset);
            float bestScore = float.NegativeInfinity;
            float maxBound = ArenaHalfExtent - 18f;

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

                    if (sionMap is not null || sionCity is not null)
                    {
                        if (IsBlocked(cx, cz, 3.8f))
                        {
                            continue;
                        }
                        if (terrain.SampleNormal(cx, cz).Ny < 0.78f)
                        {
                            continue;
                        }
                    }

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
                        if (rng.NextDouble() < 0.55)
                        {
                            ManufacturerId mfg = (rng.Next(3)) switch
                            {
                                0 => ManufacturerId.AuralianOptics,
                                1 => ManufacturerId.ThalassanForge,
                                _ => ManufacturerId.VexNineCollective
                            };
                            ulong seed = ((ulong)(uint)spec.Id << 32) ^ (uint)rng.Next();
                            drops.Add(ProceduralWeaponGenerator.RollForManufacturer(mfg, tier: rng.Next(2, 4), seed).Module);
                        }
                        else
                        {
                            drops.Add(Catalog.ImperialModules[rng.Next(Catalog.ImperialModules.Count)]);
                        }
                    }
                    break;
                }
                case SpectatorTier.Patron:
                {
                    double roll = rng.NextDouble();
                    if (roll < 0.4)
                    {
                        ManufacturerId mfg = rng.Next(2) == 0
                            ? ManufacturerId.KorrathiIronworks
                            : ManufacturerId.VexNineCollective;
                        ulong seed = ((ulong)(uint)spec.Id << 32) ^ (uint)rng.Next();
                        drops.Add(ProceduralWeaponGenerator.RollForManufacturer(mfg, tier: rng.Next(1, 3), seed).Module);
                    }
                    else if (roll < 0.65)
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

        public static FieldRepairKind RollRepairSalvage(SpectatorState spec, Random rng)
        {
            double roll = rng.NextDouble();
            return spec.Tier switch
            {
                SpectatorTier.Tourist => roll < 0.25
                    ? FieldRepairKind.InstantCoreKit
                    : (roll < 0.75 ? FieldRepairKind.SlowPatch : FieldRepairKind.None),
                SpectatorTier.Patron => roll < 0.35 ? FieldRepairKind.SlowPatch : FieldRepairKind.None,
                SpectatorTier.Exemplar => roll < 0.50 ? FieldRepairKind.SlowPatch : FieldRepairKind.None,
                _ => FieldRepairKind.None
            };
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
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, spec.Yaw);
                spec.CurrRotX = q.X;
                spec.CurrRotY = q.Y;
                spec.CurrRotZ = q.Z;
                spec.CurrRotW = q.W;
                spec.SnapPreviousPose();
                spec.ResetAimTracker(spec.Yaw);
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
                    MountRequired(grid, Catalog.GildedLance, "hp.weapon.arm_l");
                    MountRequired(grid, Catalog.ImperialAegisPd, "hp.weapon.sh_l");
                    MountRequired(grid, Catalog.TouringPlasma, "hp.weapon.sh_r");
                    MountRequired(grid, Catalog.NobleCore, "hp.engine.chest");
                    MountRequired(grid, Catalog.GoldRadiator, "hp.radiator.back_l");
                    MountRequired(grid, Catalog.GildedPlate, "hp.armor.torso");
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
                    MountRequired(grid, Catalog.Autocannon, "hp.weapon.arm_l");
                    MountRequired(grid, Catalog.Flak, "hp.weapon.arm_r");
                    MountRequired(grid, Catalog.TurboCore, "hp.engine.chest");
                    MountRequired(grid, Catalog.CopperRad, "hp.radiator.sh_l");
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: 0.6f,
                        aimSpreadRad: 0.055f,
                        maxSpeed: 26f,
                        preferredRange: 82f);
                }
                default: // Exemplar
                {
                    var grid = new ChassisGrid(Catalog.Raptor);
                    MountRequired(grid, Catalog.Autocannon, "hp.weapon.arm_r");
                    MountRequired(grid, Catalog.DieselCore, "hp.engine.chest");
                    MountRequired(grid, Catalog.CopperRad, "hp.radiator.sh_l");
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: 0.18f,
                        aimSpreadRad: 0.006f,
                        maxSpeed: Catalog.Raptor.MaxSpeed,
                        preferredRange: 58f);
                }
            }
        }
    }
}
