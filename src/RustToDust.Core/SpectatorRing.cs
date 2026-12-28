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
            TargetHoverAltY = grid.Spec.IsVtol ? float.NaN : 0f;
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
        public float ThrottleCmd { get; set; }
        public float SteerCmd { get; set; }
        public float VerticalThrottleCmd { get; set; }
        public float TargetHoverAltY { get; set; } = float.NaN;
        public bool BrakeCmd { get; set; }
        public bool FireCmd { get; set; }
        public byte FireGroupMaskCmd { get; set; }
        public float MaxThermalRatio { get; set; }
        public bool IsScrambling { get; set; }
        public sbyte DriveGearSign { get; set; }
        public float DriveReversalHoldTimer { get; set; }
        public float DriveIdleSettleTimer { get; set; }
        public float DriveDriftSnapTimer { get; set; }
        public bool AllWeaponsOutOfArc { get; set; }
        public int OutOfArcWeaponCount { get; set; }
        public int InArcWeaponCount { get; set; }
        public int DisabledWeaponCount { get; set; }

        public bool Alive => !Grid.IsDestroyed;

        public void ResetCommands()
        {
            ThrottleCmd = 0f;
            SteerCmd = 0f;
            VerticalThrottleCmd = 0f;
            BrakeCmd = true;
            FireCmd = false;
            FireGroupMaskCmd = 0;
            IsScrambling = false;
            DriveGearSign = 0;
            DriveReversalHoldTimer = 0f;
            DriveIdleSettleTimer = 0f;
            DriveDriftSnapTimer = 0f;
        }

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
            FireGroupMaskCmd = 0;
        }
    }

    public sealed class SpectatorRing
    {
        public const float InitialRadius = 1120f;
        public const float MinRadius = 85f;
        public const float GraceDuration = 45f;
        public const float ShrinkDuration = 360f;
        public const int DefaultSpectatorCount = 56;
        public const float TargetMemoryDuration = 4.0f;
        public const float ClearanceAggroThreshold = 20.0f;
        public const float ClearanceDisplayScale = ClearanceAggroThreshold * 1.5f;
        public const float CameraDroneKillAggroGain = 8.0f;
        public const float BoundaryAggroGainPerSec = 1.6f;
        public const float BoundaryAggroDistGainPerSec = 0.08f;
        public const float ClearanceAggroDecayPerSec = 0.65f;
        public const float ClearanceAggroProportionalDecayPerSec = 0.25f;
        public const float ClearanceAggroHoldSec = 2.0f;
        public const float ProvocationGraceHoldSec = 1.5f;
        public const float ProvocationDecayPerSec = 18f;
        public const float ProvocationIntentionalDamageThreshold = 55f;
        public const float ProvocationStrayDamageThreshold = 75f;
        public const int ProvocationIntentionalHitsThreshold = 3;
        public const int ProvocationStrayHitsThreshold = 4;
        public const float ProvocationSplashScale = 0.25f;
        public const float DesertLateGrandstandFloorM = 195f;
        public const float SionLateGrandstandFloorM = 230f;
        public const float LateGrandstandRampStartDesert = 220f;
        public const float LateGrandstandRampStartSion = 260f;

        private struct ContenderAwareness
        {
            public bool HasKnownPos;
            public float LastKnownX;
            public float LastKnownY;
            public float LastKnownZ;
            public float TimeSinceSeen;
            public float ClearanceAggro;
            public float AggroHoldTimer;
            public float ReinforceTimer;
            public int ReinforceCount;
        }

        private struct ProvocationLedgerEntry
        {
            public float AccumulatedDamage;
            public float HoldTimer;
            public float DirectHitCharge;
            public int DirectHitCount;
        }

        private readonly List<SpectatorState> _spectators = new();
        private readonly ContenderAwareness[] _awarenessByContender = new ContenderAwareness[MatchState.ContenderCount];
        private readonly ProvocationLedgerEntry[] _provocationLedger;
        private int _nextSpectatorSerial;

        public SpectatorRing(
            int seed = 1337,
            int count = DefaultSpectatorCount,
            float initialRadius = InitialRadius,
            float minRadius = MinRadius,
            float arenaHalfExtent = TerrainField.HalfExtent,
            float finalCenterX = 0f,
            float finalCenterZ = 0f)
        {
            Seed = seed;
            var rng = new Random(seed);
            StartRadius = initialRadius;
            EndRadius = minRadius;
            ArenaHalfExtent = arenaHalfExtent;
            FinalCenterX = finalCenterX;
            FinalCenterZ = finalCenterZ;
            SafeRadius = StartRadius;
            SafeCenterX = 0f;
            SafeCenterZ = 0f;
            for (int i = 0; i < _awarenessByContender.Length; i++)
            {
                _awarenessByContender[i].TimeSinceSeen = TargetMemoryDuration + 1f;
            }
            SpawnRing(rng, count);
            _provocationLedger = new ProvocationLedgerEntry[_spectators.Count * MatchState.ContenderCount];
            _nextSpectatorSerial = _spectators.Count;
        }

        public int Seed { get; }
        public float StartRadius { get; }
        public float EndRadius { get; }
        public float ArenaHalfExtent { get; }
        public float FinalCenterX { get; private set; }
        public float FinalCenterZ { get; private set; }
        public float SafeCenterX { get; private set; }
        public float SafeCenterZ { get; private set; }
        public float SafeRadius { get; private set; }
        public IReadOnlyList<SpectatorState> Spectators => _spectators;

        public int AllocateNextSpectatorId() => 1000 + _nextSpectatorSerial++;

        public int ResolveSlotIndex(int spectatorIdOrSlot)
        {
            if ((uint)spectatorIdOrSlot < (uint)_spectators.Count)
            {
                return spectatorIdOrSlot;
            }
            for (int i = 0; i < _spectators.Count; i++)
            {
                if (_spectators[i].Id == spectatorIdOrSlot)
                {
                    return i;
                }
            }
            return -1;
        }

        public void ApplyReplicatedSlotReplacement(int slotIndex, SpectatorState fresh)
        {
            if ((uint)slotIndex >= (uint)_spectators.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            }
            ArgumentNullException.ThrowIfNull(fresh);
            _spectators[slotIndex] = fresh;
        }

        public void SetReplicatedFinalCenter(float x, float z)
        {
            FinalCenterX = x;
            FinalCenterZ = z;
            (SafeCenterX, SafeCenterZ) = CenterAtRadius(SafeRadius);
        }

        public void SetReplicatedSafeRadius(float radius)
        {
            SafeRadius = radius;
            (SafeCenterX, SafeCenterZ) = CenterAtRadius(SafeRadius);
        }

        public (float X, float Z) CenterAtRadius(float radius) =>
            InterpolateCenter(radius, StartRadius, EndRadius, FinalCenterX, FinalCenterZ);

        public static (float X, float Z) InterpolateCenter(
            float radius,
            float startRadius,
            float endRadius,
            float finalCenterX,
            float finalCenterZ)
        {
            float span = startRadius - endRadius;
            if (span <= 1e-4f)
            {
                return (finalCenterX, finalCenterZ);
            }
            float s = Math.Clamp((radius - endRadius) / span, 0f, 1f);
            float k = 1f - s;
            return (finalCenterX * k, finalCenterZ * k);
        }

        public float SignedOutsideDistance(float x, float z)
        {
            float dx = x - SafeCenterX;
            float dz = z - SafeCenterZ;
            return MathF.Sqrt(dx * dx + dz * dz) - SafeRadius;
        }

        public float OutsideDistance(float x, float z) =>
            MathF.Max(0f, SignedOutsideDistance(x, z));

        public float GetContenderClearanceAggro(int contenderId) =>
            (uint)contenderId < (uint)_awarenessByContender.Length
                ? _awarenessByContender[contenderId].ClearanceAggro
                : 0f;

        public bool TryGetContenderAwareness(
            int contenderId,
            out float lastKnownX,
            out float lastKnownY,
            out float lastKnownZ,
            out float timeSinceSeen)
        {
            if ((uint)contenderId < (uint)_awarenessByContender.Length &&
                _awarenessByContender[contenderId].HasKnownPos)
            {
                ref readonly var aw = ref _awarenessByContender[contenderId];
                lastKnownX = aw.LastKnownX;
                lastKnownY = aw.LastKnownY;
                lastKnownZ = aw.LastKnownZ;
                timeSinceSeen = aw.TimeSinceSeen;
                return true;
            }

            lastKnownX = 0f;
            lastKnownY = 0f;
            lastKnownZ = 0f;
            timeSinceSeen = float.PositiveInfinity;
            return false;
        }

        public float GetContenderClearanceRatio(int contenderId) =>
            Math.Clamp(GetContenderClearanceAggro(contenderId) / ClearanceDisplayScale, 0f, 1f);

        public byte GetContenderClearanceAggroByte(int contenderId) =>
            (byte)Math.Clamp((int)MathF.Round(GetContenderClearanceRatio(contenderId) * 255f), 0, 255);

        public void SetReplicatedClearanceRatio(int contenderId, float ratio)
        {
            if ((uint)contenderId < (uint)_awarenessByContender.Length)
            {
                _awarenessByContender[contenderId].ClearanceAggro = Math.Clamp(ratio, 0f, 1f) * ClearanceDisplayScale;
            }
        }

        public void SetReplicatedClearanceAggroByte(int contenderId, byte aggroByte) =>
            SetReplicatedClearanceRatio(contenderId, aggroByte / 255f);

        public void OnCameraDroneDestroyed(
            int attackerContenderId,
            float droneX,
            float droneY,
            float droneZ,
            out float newAggro,
            out bool crossedThreshold)
        {
            if ((uint)attackerContenderId >= (uint)_awarenessByContender.Length)
            {
                newAggro = 0f;
                crossedThreshold = false;
                return;
            }

            ref var aw = ref _awarenessByContender[attackerContenderId];
            float prev = aw.ClearanceAggro;
            aw.ClearanceAggro = prev + CameraDroneKillAggroGain;
            aw.AggroHoldTimer = ClearanceAggroHoldSec;
            newAggro = aw.ClearanceAggro;
            crossedThreshold = prev < ClearanceAggroThreshold && newAggro >= ClearanceAggroThreshold;

            if (newAggro >= ClearanceAggroThreshold && (!aw.HasKnownPos || aw.TimeSinceSeen >= TargetMemoryDuration))
            {
                // Public sky incident coordinate ONLY — NEVER occluded shooter mech coordinates!
                aw.HasKnownPos = true;
                aw.LastKnownX = droneX;
                aw.LastKnownY = droneY;
                aw.LastKnownZ = droneZ;
                aw.TimeSinceSeen = 0f;
            }
        }

        public void ReportBroadcastSighting(int contenderId, float x, float y, float z)
        {
            if ((uint)contenderId >= (uint)_awarenessByContender.Length)
            {
                return;
            }

            ref var aw = ref _awarenessByContender[contenderId];
            aw.HasKnownPos = true;
            aw.LastKnownX = x;
            aw.LastKnownY = y;
            aw.LastKnownZ = z;
            aw.TimeSinceSeen = 0f;
        }

        public void UpdateSafeRadius(float matchTime)
        {
            if (matchTime <= GraceDuration)
            {
                SafeRadius = StartRadius;
                (SafeCenterX, SafeCenterZ) = CenterAtRadius(SafeRadius);
                return;
            }

            float t = Math.Clamp((matchTime - GraceDuration) / ShrinkDuration, 0f, 1f);
            SafeRadius = StartRadius + (EndRadius - StartRadius) * t;
            (SafeCenterX, SafeCenterZ) = CenterAtRadius(SafeRadius);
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

            // Step 1: Update single-owner ClearanceAggro and live-LOS ring awareness.
            for (int c = 0; c < contenders.Length; c++)
            {
                var contender = contenders[c];
                if ((uint)contender.Id >= (uint)_awarenessByContender.Length)
                {
                    continue;
                }
                ref var aw = ref _awarenessByContender[contender.Id];
                if (!contender.Alive)
                {
                    aw.HasKnownPos = false;
                    aw.TimeSinceSeen = TargetMemoryDuration + 1f;
                    aw.ClearanceAggro = 0f;
                    aw.AggroHoldTimer = 0f;
                    aw.ReinforceTimer = 0f;
                    ClearContenderProvocation(contender.Id);
                    continue;
                }

                if (dt > 0f)
                {
                    AdvanceContenderProvocationDecay(contender.Id, dt);
                }

                float outsideDist = ComputeOutsideDist(contender);
                if (dt > 0f)
                {
                    if (outsideDist > 0f)
                    {
                        aw.ClearanceAggro += (BoundaryAggroGainPerSec + outsideDist * BoundaryAggroDistGainPerSec) * dt;
                        aw.AggroHoldTimer = ClearanceAggroHoldSec;
                    }
                    else if (aw.ClearanceAggro > 0f)
                    {
                        if (aw.AggroHoldTimer > 0f)
                        {
                            aw.AggroHoldTimer = MathF.Max(0f, aw.AggroHoldTimer - dt);
                        }
                        else
                        {
                            float excess = MathF.Max(0f, aw.ClearanceAggro - ClearanceAggroThreshold);
                            float decay = (ClearanceAggroDecayPerSec + excess * ClearanceAggroProportionalDecayPerSec) * dt;
                            aw.ClearanceAggro = MathF.Max(0f, aw.ClearanceAggro - decay);
                        }
                    }
                }

                if (ComputeClearancePressure(contender) <= 0f)
                {
                    aw.HasKnownPos = false;
                    aw.TimeSinceSeen = TargetMemoryDuration + 1f;
                    aw.ReinforceTimer = 0f;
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
                        if (IsClearedReadyForNeutral(spec))
                        {
                            ResetToNeutral(spec);
                        }
                        else
                        {
                            spec.Stance = SpectatorStance.Cleared;
                            int slotIdx = FindSlotIndex(spec);
                            if (slotIdx >= 0)
                            {
                                ClearSlotProvocation(slotIdx);
                            }
                            ReleaseClearedToNeutralOrOutwardHold(spec);
                        }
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
                        ComputeClearancePressure(contact) <= 0f)
                    {
                        ReleaseClearedToNeutralOrOutwardHold(spec);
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

            // Step 3: Balance Cleared assignments per pressured contender without reading occluded coords.
            int n = contenders.Length;
            int aliveSpecCount = 0;
            for (int i = 0; i < specCount; i++)
            {
                if (_spectators[i].Alive)
                {
                    aliveSpecCount++;
                }
            }

            Span<float> pressures = n <= 32 ? stackalloc float[n] : new float[n];
            Span<int> rawAllowed = n <= 32 ? stackalloc int[n] : new int[n];
            Span<int> effectiveAllowed = n <= 32 ? stackalloc int[n] : new int[n];
            Span<int> clearedCounts = n <= 32 ? stackalloc int[n] : new int[n];
            Span<bool> hasDemand = n <= 32 ? stackalloc bool[n] : new bool[n];

            int totalDemandRaw = 0;
            for (int c = 0; c < n; c++)
            {
                var contender = contenders[c];
                if (!contender.Alive)
                {
                    continue;
                }

                float pressure = ComputeClearancePressure(contender);
                pressures[c] = pressure;
                if (pressure <= 0f)
                {
                    continue;
                }

                float aggro = (uint)contender.Id < (uint)_awarenessByContender.Length
                    ? _awarenessByContender[contender.Id].ClearanceAggro
                    : 0f;
                int raw = RingEscalation.HuntersAllowed(aggro);
                rawAllowed[c] = raw;
                effectiveAllowed[c] = raw;
                clearedCounts[c] = CountClearedFor(contender.Id);

                bool known = (uint)contender.Id < (uint)_awarenessByContender.Length &&
                             _awarenessByContender[contender.Id].HasKnownPos;
                bool anyLos = known || hasLos is null;
                if (!anyLos)
                {
                    for (int i = 0; i < specCount; i++)
                    {
                        var spec = _spectators[i];
                        if (spec.Alive &&
                            (spec.Stance == SpectatorStance.Neutral ||
                             (spec.Stance == SpectatorStance.Cleared && spec.TargetContenderId == contender.Id)) &&
                            CheckLosCached(losCache, c, i, in contender))
                        {
                            anyLos = true;
                            break;
                        }
                    }
                }

                hasDemand[c] = anyLos;
                if (anyLos)
                {
                    totalDemandRaw += raw;
                }
            }

            if (totalDemandRaw > aliveSpecCount && aliveSpecCount > 0)
            {
                for (int c = 0; c < n; c++)
                {
                    if (hasDemand[c])
                    {
                        effectiveAllowed[c] = Math.Max(1, (int)((long)aliveSpecCount * rawAllowed[c] / totalDemandRaw));
                    }
                }
            }

            // Drop excess across all pressured contenders before Pass 1/Pass 2 claim freed watchers.
            for (int c = 0; c < n; c++)
            {
                if (pressures[c] <= 0f)
                {
                    continue;
                }
                int contenderId = contenders[c].Id;
                while (clearedCounts[c] > effectiveAllowed[c])
                {
                    int dropIdx = FindExcessClearedToDrop(contenderId);
                    if (dropIdx < 0)
                    {
                        break;
                    }
                    ReleaseClearedToNeutralOrOutwardHold(_spectators[dropIdx]);
                    clearedCounts[c]--;
                }
            }

            for (int c = 0; c < n; c++)
            {
                if (pressures[c] <= 0f)
                {
                    continue;
                }

                var contender = contenders[c];
                int allowedCleared = effectiveAllowed[c];
                int currentCleared = clearedCounts[c];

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
                            ReleaseClearedToNeutralOrOutwardHold(_spectators[staleIdx]);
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
                    float maxPass2RadiusSq = aw.ClearanceAggro >= ClearanceAggroThreshold
                        ? 1600f * 1600f
                        : 240f * 240f;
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

                    // If Neutral spectators in Pass 2 radius are exhausted while another pressured contender
                    // holds strictly more Cleared no-LOS watchers, rebalance without letting anyone starve.
                    while (currentCleared < allowedCleared)
                    {
                        int bestIdx = -1;
                        int bestOtherIdx = -1;
                        int bestOtherCount = 0;
                        float bestDistSq = float.PositiveInfinity;

                        for (int i = 0; i < _spectators.Count; i++)
                        {
                            var spec = _spectators[i];
                            if (!spec.Alive ||
                                spec.Stance != SpectatorStance.Cleared ||
                                spec.HasTargetLos ||
                                !spec.TargetContenderId.HasValue ||
                                spec.TargetContenderId.Value == contender.Id)
                            {
                                continue;
                            }

                            int otherIdx = -1;
                            int targetId = spec.TargetContenderId.Value;
                            for (int o = 0; o < n; o++)
                            {
                                if (contenders[o].Id == targetId)
                                {
                                    otherIdx = o;
                                    break;
                                }
                            }
                            if (otherIdx < 0 || clearedCounts[otherIdx] < currentCleared + 2)
                            {
                                continue;
                            }

                            float dx = spec.X - aw.LastKnownX;
                            float dz = spec.Z - aw.LastKnownZ;
                            float d2 = dx * dx + dz * dz;
                            if (d2 > maxPass2RadiusSq)
                            {
                                continue;
                            }

                            int otherCount = clearedCounts[otherIdx];
                            if (bestIdx < 0 ||
                                otherCount > bestOtherCount ||
                                (otherCount == bestOtherCount && d2 < bestDistSq))
                            {
                                bestIdx = i;
                                bestOtherIdx = otherIdx;
                                bestOtherCount = otherCount;
                                bestDistSq = d2;
                            }
                        }

                        if (bestIdx < 0)
                        {
                            break;
                        }

                        var stolen = _spectators[bestIdx];
                        clearedCounts[bestOtherIdx]--;
                        stolen.TargetContenderId = contender.Id;
                        stolen.HasTargetLos = false;
                        stolen.LastKnownTargetX = aw.LastKnownX;
                        stolen.LastKnownTargetY = aw.LastKnownY;
                        stolen.LastKnownTargetZ = aw.LastKnownZ;
                        stolen.TimeSinceLastSeen = aw.TimeSinceSeen;
                        currentCleared++;
                    }
                }

                clearedCounts[c] = currentCleared;
            }
        }

        public int StepEscalation(float dt, ReadOnlySpan<RingContact> contenders, Span<ReinforcementRequest> dest)
        {
            if (dt <= 0f || dest.Length == 0 || _spectators.Count == 0)
            {
                return 0;
            }

            int specCount = _spectators.Count;
            Span<bool> claimed = specCount <= 256 ? stackalloc bool[specCount] : new bool[specCount];
            claimed.Clear();

            int emitted = 0;
            for (int c = 0; c < contenders.Length && emitted < dest.Length; c++)
            {
                var contender = contenders[c];
                if (!contender.Alive || (uint)contender.Id >= (uint)_awarenessByContender.Length)
                {
                    continue;
                }

                ref var aw = ref _awarenessByContender[contender.Id];
                if (ComputeOutsideDist(contender) <= 0f)
                {
                    aw.ReinforceTimer = 0f;
                    continue;
                }

                float aggro = aw.ClearanceAggro;
                float interval = RingEscalation.ReinforceIntervalSec(aggro);
                aw.ReinforceTimer += dt;
                if (aw.ReinforceTimer < interval)
                {
                    continue;
                }

                int vtolHunters = 0;
                int losHunters = 0;
                for (int i = 0; i < specCount; i++)
                {
                    var s = _spectators[i];
                    if (!s.Alive || s.Stance == SpectatorStance.Neutral || s.TargetContenderId != contender.Id)
                    {
                        continue;
                    }
                    if (s.Grid.Spec.IsVtol)
                    {
                        vtolHunters++;
                    }
                    if (s.HasTargetLos)
                    {
                        losHunters++;
                    }
                }

                bool airborne = aggro >= RingEscalation.Default.VtolAggro &&
                    (vtolHunters == 0 ||
                     (losHunters == 0 && vtolHunters < 3) ||
                     ((aw.ReinforceCount & 1) == 1 && vtolHunters < 4));
                int gearTier = RingEscalation.ReinforceGearTier(aggro, airborne);
                SpectatorTier desiredSpecTier = SpectatorLoadouts.TierForGearTier(gearTier);
                ChassisSpec desiredChassis = RingEscalation.ReinforceChassis(aggro, airborne);

                int slotIdx = -1;
                bool retiresAlive = false;
                for (int i = 0; i < specCount; i++)
                {
                    if (!claimed[i] && !_spectators[i].Alive)
                    {
                        slotIdx = i;
                        break;
                    }
                }

                if (slotIdx < 0)
                {
                    int bestIsNeutral = -1;
                    int bestIsNonVtol = -1;
                    int bestTierRank = int.MaxValue;
                    float bestDistSq = -1f;

                    for (int i = 0; i < specCount; i++)
                    {
                        if (claimed[i])
                        {
                            continue;
                        }
                        var s = _spectators[i];
                        if (!s.Alive || s.HasTargetLos || s.Stance == SpectatorStance.Provoked)
                        {
                            continue;
                        }
                        bool strictlyLower = (int)s.Tier < (int)desiredSpecTier || (airborne && !s.Grid.Spec.IsVtol);
                        if (!strictlyLower)
                        {
                            continue;
                        }

                        int isNeutral = s.Stance == SpectatorStance.Neutral ? 1 : 0;
                        int isNonVtol = !s.Grid.Spec.IsVtol ? 1 : 0;
                        int tierRank = (int)s.Tier;
                        float dx = s.X - contender.X;
                        float dz = s.Z - contender.Z;
                        float distSq = dx * dx + dz * dz;

                        bool better = isNeutral > bestIsNeutral ||
                            (isNeutral == bestIsNeutral && (isNonVtol > bestIsNonVtol ||
                            (isNonVtol == bestIsNonVtol && (tierRank < bestTierRank ||
                            (tierRank == bestTierRank && distSq > bestDistSq)))));
                        if (better)
                        {
                            bestIsNeutral = isNeutral;
                            bestIsNonVtol = isNonVtol;
                            bestTierRank = tierRank;
                            bestDistSq = distSq;
                            slotIdx = i;
                            retiresAlive = true;
                        }
                    }
                }

                if (slotIdx < 0)
                {
                    aw.ReinforceTimer = interval;
                    continue;
                }

                claimed[slotIdx] = true;
                aw.ReinforceTimer = 0f;
                aw.ReinforceCount++;
                dest[emitted++] = new ReinforcementRequest(
                    SlotIndex: slotIdx,
                    ContenderId: contender.Id,
                    GearTier: gearTier,
                    Chassis: desiredChassis,
                    RetiresAliveSlot: retiresAlive);
            }

            return emitted;
        }

        public void ReplaceSlot(int index, SpectatorState fresh, bool allowReplaceAlive = false)
        {
            if ((uint)index >= (uint)_spectators.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            ArgumentNullException.ThrowIfNull(fresh);
            if (_spectators[index].Alive && !allowReplaceAlive)
            {
                throw new InvalidOperationException(
                    $"Cannot replace spectator slot {index} while spectator {_spectators[index].Id} is still alive.");
            }

            if (fresh.Stance == SpectatorStance.Cleared &&
                fresh.TargetContenderId is int targetId &&
                (uint)targetId < (uint)_awarenessByContender.Length)
            {
                ref readonly var aw = ref _awarenessByContender[targetId];
                fresh.HasTargetLos = false;
                if (aw.HasKnownPos)
                {
                    fresh.LastKnownTargetX = aw.LastKnownX;
                    fresh.LastKnownTargetY = aw.LastKnownY;
                    fresh.LastKnownTargetZ = aw.LastKnownZ;
                    fresh.TimeSinceLastSeen = aw.TimeSinceSeen;
                }
                else
                {
                    fresh.LastKnownTargetX = 0f;
                    fresh.LastKnownTargetY = 0f;
                    fresh.LastKnownTargetZ = 0f;
                    fresh.TimeSinceLastSeen = TargetMemoryDuration + 1f;
                }
            }

            ClearSlotProvocation(index);
            _spectators[index] = fresh;
        }

        public bool OnSpectatorDamaged(
            SpectatorState spectator,
            int attackerContenderId,
            float? incomingDirX = null,
            float? incomingDirZ = null,
            float damage = 100f,
            bool isSplash = false,
            bool isIntentionalAim = true)
        {
            if (!spectator.Alive || damage <= 0f)
            {
                return false;
            }

            if (spectator.Stance == SpectatorStance.Neutral || spectator.Stance == SpectatorStance.Cleared)
            {
                bool shouldProvoke;
                int slotIdx = FindSlotIndex(spectator);
                if (slotIdx >= 0 && (uint)attackerContenderId < (uint)MatchState.ContenderCount)
                {
                    float scaledDmg = isSplash ? damage * ProvocationSplashScale : damage;
                    ref var entry = ref _provocationLedger[slotIdx * MatchState.ContenderCount + attackerContenderId];
                    entry.AccumulatedDamage += scaledDmg;
                    if (!isSplash)
                    {
                        entry.DirectHitCharge += 1f;
                        entry.DirectHitCount = (int)MathF.Ceiling(entry.DirectHitCharge - 1e-3f);
                    }
                    entry.HoldTimer = ProvocationGraceHoldSec;

                    float dmgThreshold = isIntentionalAim
                        ? ProvocationIntentionalDamageThreshold
                        : ProvocationStrayDamageThreshold;
                    int hitThreshold = isIntentionalAim
                        ? ProvocationIntentionalHitsThreshold
                        : ProvocationStrayHitsThreshold;

                    // Splash grazes alone (0 direct hits) never solo-provoke; once a direct hit lands or threshold is met, provoke.
                    shouldProvoke = (!isSplash || entry.DirectHitCount > 0) &&
                        (entry.AccumulatedDamage >= dmgThreshold || entry.DirectHitCount >= hitThreshold);
                }
                else
                {
                    float dmgThreshold = isIntentionalAim
                        ? ProvocationIntentionalDamageThreshold
                        : ProvocationStrayDamageThreshold;
                    shouldProvoke = !isSplash && damage >= dmgThreshold;
                }

                if (!shouldProvoke)
                {
                    return false;
                }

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

        private float ComputeOutsideDist(in RingContact contact) =>
            OutsideDistance(contact.X, contact.Z);

        private float ComputeClearancePressure(in RingContact contact)
        {
            float outsideDist = ComputeOutsideDist(in contact);
            float aggroExcess = 0f;
            if ((uint)contact.Id < (uint)_awarenessByContender.Length)
            {
                float aggro = _awarenessByContender[contact.Id].ClearanceAggro;
                if (aggro >= ClearanceAggroThreshold)
                {
                    aggroExcess = 0.01f + (aggro - ClearanceAggroThreshold);
                }
            }
            return outsideDist + aggroExcess;
        }

        private bool IsClearedReadyForNeutral(SpectatorState spec)
        {
            if (spec.Grid.Spec.IsVtol)
            {
                return true;
            }

            float dx = spec.X - SafeCenterX;
            float dz = spec.Z - SafeCenterZ;
            float selfR = MathF.Sqrt(dx * dx + dz * dz);
            float hardFloor = SafeRadius + 24f;
            if (spec.Tier == SpectatorTier.Tourist)
            {
                float grandstandFloor = StartRadius > 800f ? SionLateGrandstandFloorM : DesertLateGrandstandFloorM;
                hardFloor = MathF.Max(hardFloor, grandstandFloor);
            }

            float outX = selfR > 1e-3f ? dx / selfR : 0f;
            float outZ = selfR > 1e-3f ? dz / selfR : 0f;
            float inwardVel = -(spec.VelX * outX + spec.VelZ * outZ);
            float margin = inwardVel > 0.15f
                ? MathF.Max(6f, 6f + inwardVel * 0.7f + (inwardVel * inwardVel) / 7.5f)
                : 0.5f;
            return selfR >= hardFloor + margin;
        }

        private void ReleaseClearedToNeutralOrOutwardHold(SpectatorState spec)
        {
            if (IsClearedReadyForNeutral(spec))
            {
                ResetToNeutral(spec);
                return;
            }

            // Hold Cleared stance (with target cleared) until safely outside hardFloor + margin
            // so returning Patrons/Exemplars/Tourists never drop back to Neutral while still inside floor moving inward.
            spec.TargetContenderId = null;
            spec.HasTargetLos = false;
            spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
        }

        private void ResetToNeutral(SpectatorState spec)
        {
            spec.Stance = SpectatorStance.Neutral;
            spec.TargetContenderId = null;
            spec.HasTargetLos = false;
            spec.TimeSinceLastSeen = TargetMemoryDuration + 1f;
            int slotIdx = FindSlotIndex(spec);
            if (slotIdx >= 0)
            {
                ClearSlotProvocation(slotIdx);
            }
        }

        private int FindSlotIndex(SpectatorState spec)
        {
            for (int i = 0; i < _spectators.Count; i++)
            {
                if (ReferenceEquals(_spectators[i], spec) || _spectators[i].Id == spec.Id)
                {
                    return i;
                }
            }
            return -1;
        }

        private void ClearSlotProvocation(int slotIdx)
        {
            if ((uint)slotIdx >= (uint)_spectators.Count)
            {
                return;
            }
            int rowStart = slotIdx * MatchState.ContenderCount;
            Array.Clear(_provocationLedger, rowStart, MatchState.ContenderCount);
        }

        private void ClearContenderProvocation(int contenderId)
        {
            if ((uint)contenderId >= (uint)MatchState.ContenderCount)
            {
                return;
            }
            for (int s = 0; s < _spectators.Count; s++)
            {
                _provocationLedger[s * MatchState.ContenderCount + contenderId] = default;
            }
        }

        private void AdvanceContenderProvocationDecay(int contenderId, float dt)
        {
            if ((uint)contenderId >= (uint)MatchState.ContenderCount)
            {
                return;
            }
            for (int s = 0; s < _spectators.Count; s++)
            {
                ref var entry = ref _provocationLedger[s * MatchState.ContenderCount + contenderId];
                if (entry.HoldTimer > 0f)
                {
                    entry.HoldTimer = MathF.Max(0f, entry.HoldTimer - dt);
                }
                else if (entry.AccumulatedDamage > 0f || entry.DirectHitCount > 0 || entry.DirectHitCharge > 0f)
                {
                    float prevDmg = entry.AccumulatedDamage;
                    float newDmg = MathF.Max(0f, prevDmg - ProvocationDecayPerSec * dt);
                    entry.AccumulatedDamage = newDmg;
                    if (newDmg <= 0f)
                    {
                        entry.DirectHitCharge = 0f;
                        entry.DirectHitCount = 0;
                    }
                    else if (entry.DirectHitCharge > 0f)
                    {
                        float scaledCharge = prevDmg > 1e-4f
                            ? entry.DirectHitCharge * (newDmg / prevDmg)
                            : 0f;
                        entry.DirectHitCharge = MathF.Max(0f, MathF.Min(scaledCharge, entry.DirectHitCharge - dt));
                        entry.DirectHitCount = entry.DirectHitCharge > 1e-3f
                            ? (int)MathF.Ceiling(entry.DirectHitCharge - 1e-3f)
                            : 0;
                    }
                }
            }
        }

        private void UpdateWatcherTracking(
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
                if ((uint)contact.Id < (uint)_awarenessByContender.Length)
                {
                    ref readonly var aw = ref _awarenessByContender[contact.Id];
                    if (aw.HasKnownPos && aw.TimeSinceSeen < spec.TimeSinceLastSeen)
                    {
                        spec.LastKnownTargetX = aw.LastKnownX;
                        spec.LastKnownTargetY = aw.LastKnownY;
                        spec.LastKnownTargetZ = aw.LastKnownZ;
                        spec.TimeSinceLastSeen = aw.TimeSinceSeen;
                    }
                }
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
            if (spec.Tier == SpectatorTier.Tourist)
            {
                bool isSion = StartRadius > 800f;
                float rampStart = isSion ? LateGrandstandRampStartSion : LateGrandstandRampStartDesert;
                if (SafeRadius < rampStart)
                {
                    float floor = isSion ? SionLateGrandstandFloorM : DesertLateGrandstandFloorM;
                    float staggeredFloor = floor + 4f + MathF.Max(0f, spec.RingOffset - 25f) * 0.4f;
                    r = MathF.Max(r, staggeredFloor);
                }
            }
            return (SafeCenterX + MathF.Cos(spec.RingAngle) * r, SafeCenterZ + MathF.Sin(spec.RingAngle) * r);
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
                spec.Yaw = MathF.Atan2(SafeCenterX - px, SafeCenterZ - pz);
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
                    WeaponGroupRules.GenerateWeaponGroups(grid);
                    var (radarSig, aimSpread, maxSpeed, prefRange) = SpectatorLoadouts.GetTierDefaults(tier, grid.Spec);
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: radarSig,
                        aimSpreadRad: aimSpread,
                        maxSpeed: maxSpeed,
                        preferredRange: prefRange);
                }
                case SpectatorTier.Patron:
                {
                    var grid = new ChassisGrid(Catalog.Raptor);
                    MountRequired(grid, Catalog.Autocannon, "hp.weapon.arm_l");
                    MountRequired(grid, Catalog.Flak, "hp.weapon.arm_r");
                    MountRequired(grid, Catalog.TurboCore, "hp.engine.chest");
                    MountRequired(grid, Catalog.CopperRad, "hp.radiator.sh_l");
                    WeaponGroupRules.GenerateWeaponGroups(grid);
                    var (radarSig, aimSpread, maxSpeed, prefRange) = SpectatorLoadouts.GetTierDefaults(tier, grid.Spec);
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: radarSig,
                        aimSpreadRad: aimSpread,
                        maxSpeed: maxSpeed,
                        preferredRange: prefRange);
                }
                default: // Exemplar
                {
                    var grid = new ChassisGrid(Catalog.Raptor);
                    MountRequired(grid, Catalog.Autocannon, "hp.weapon.arm_r");
                    MountRequired(grid, Catalog.DieselCore, "hp.engine.chest");
                    MountRequired(grid, Catalog.CopperRad, "hp.radiator.sh_l");
                    WeaponGroupRules.GenerateWeaponGroups(grid);
                    var (radarSig, aimSpread, maxSpeed, prefRange) = SpectatorLoadouts.GetTierDefaults(tier, grid.Spec);
                    return new SpectatorState(
                        id, tier, grid, angle, ringOffset,
                        radarSignature: radarSig,
                        aimSpreadRad: aimSpread,
                        maxSpeed: maxSpeed,
                        preferredRange: prefRange);
                }
            }
        }
    }
}
