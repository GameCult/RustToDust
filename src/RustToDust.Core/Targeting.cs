using System;
using System.Numerics;

namespace RustToDust.Core
{
    public enum TargetKind : byte
    {
        None = 0,
        Contender = 1,
        Spectator = 2
    }

    public enum TargetSelectionOp : byte
    {
        None = 0,
        SelectExplicit = 1,
        SelectUnderReticle = 2,
        CycleNext = 3,
        CyclePrev = 4,
        SelectNearest = 5,
        Clear = 6
    }

    public static class TargetStableIds
    {
        public const ulong ContenderBase = 1000UL;
        public const ulong SpectatorBase = 3000UL;
        public const ulong CameraDroneBase = 20_000UL;

        public static ulong ForContender(int contenderId) => ContenderBase + (ulong)contenderId;
        public static ulong ForSpectator(int spectatorId) => SpectatorBase + (ulong)spectatorId;
        public static ulong ForCameraDrone(int droneId) => CameraDroneBase + (ulong)droneId;

        public static bool IsCameraDrone(ulong stableId) =>
            stableId >= CameraDroneBase && stableId < CameraDroneBase + CameraDroneSwarm.MaxCapacity;

        public static bool TryDecodeCameraDroneId(ulong stableId, out ushort droneId)
        {
            if (IsCameraDrone(stableId))
            {
                droneId = (ushort)(stableId - CameraDroneBase);
                return true;
            }
            droneId = 0;
            return false;
        }

        public static bool TryDecode(ulong stableId, out TargetKind kind, out int entityId)
        {
            if (stableId >= ContenderBase && stableId < ContenderBase + MatchState.ContenderCount)
            {
                kind = TargetKind.Contender;
                entityId = (int)(stableId - ContenderBase);
                return true;
            }
            if (stableId >= SpectatorBase && stableId < SpectatorBase + 256UL)
            {
                kind = TargetKind.Spectator;
                entityId = (int)(stableId - SpectatorBase);
                return true;
            }
            kind = TargetKind.None;
            entityId = -1;
            return false;
        }
    }

    public sealed class TargetLockState
    {
        public const int MaxArmorCells = 64;
        public const float HardLockThreshold = 0.99f;
        public const float DefaultLosLostGraceSeconds = 1.5f;
        public const float LockBuildRatePerSec = 1.6f;
        public const float LockDecayRatePerSec = 0.6f;
        public const float LockDecayFloor = 0.15f;
        public const float LockBuildConeDeg = 14f;
        public const float ReticleSelectConeDeg = 12f;
        public const float BaseMaxTargetRangeM = 450f;

        public static float GetEffectiveMaxTargetRangeM(MatchState? state) =>
            BaseMaxTargetRangeM * (state?.Weather.GetSensorRangeMultiplier() ?? 1f);

        public ulong LockedStableId { get; set; }
        public TargetKind Kind { get; set; }
        public int EntityId { get; set; } = -1;
        public bool HasLiveLos { get; set; }
        public float LockProgress { get; set; }
        public bool IsHardLocked => LockedStableId != 0 && LockProgress >= HardLockThreshold;
        public float LosLostGraceRemaining { get; set; }
        public bool IncomingMissileLock { get; set; }

        // Frozen display snapshot: ONLY updated while HasLiveLos == true (zero wall-hack telemetry leakage).
        public string LastKnownName { get; set; } = string.Empty;
        public string LastKnownChassisId { get; set; } = string.Empty;
        public float LastKnownX { get; set; }
        public float LastKnownY { get; set; }
        public float LastKnownZ { get; set; }
        public float LastKnownVelX { get; set; }
        public float LastKnownVelY { get; set; }
        public float LastKnownVelZ { get; set; }
        public float LastKnownCoreHp { get; set; }
        public float LastKnownMaxCoreHp { get; set; }
        public float LastKnownCoreHpRatio => LastKnownMaxCoreHp > 0f ? Math.Clamp(LastKnownCoreHp / LastKnownMaxCoreHp, 0f, 1f) : 0f;
        public float LastKnownMaxThermalRatio { get; set; }
        public byte[] LastKnownArmorBytes { get; } = new byte[MaxArmorCells];
        public int LastKnownArmorLen { get; set; }

        // Server-side delta tracking for PVS-gated LockedTargetTelemetryEvent emission.
        public ulong LastSentTargetStableId { get; set; }
        public int LastSentTargetDamageVersion { get; set; } = -1;
        public int LastSentTargetLoadoutVersion { get; set; } = -1;

        public void CopyArmorBytes(ReadOnlySpan<byte> src)
        {
            int len = Math.Min(src.Length, LastKnownArmorBytes.Length);
            if (len > 0)
            {
                src.Slice(0, len).CopyTo(LastKnownArmorBytes);
            }
            if (len < LastKnownArmorBytes.Length)
            {
                Array.Clear(LastKnownArmorBytes, len, LastKnownArmorBytes.Length - len);
            }
            LastKnownArmorLen = len;
        }

        public void ResetTelemetryDelta()
        {
            LastSentTargetStableId = 0;
            LastSentTargetDamageVersion = -1;
            LastSentTargetLoadoutVersion = -1;
        }

        public void Clear()
        {
            LockedStableId = 0;
            Kind = TargetKind.None;
            EntityId = -1;
            HasLiveLos = false;
            LockProgress = 0f;
            LosLostGraceRemaining = 0f;
            LastKnownName = string.Empty;
            LastKnownChassisId = string.Empty;
            LastKnownX = 0f;
            LastKnownY = 0f;
            LastKnownZ = 0f;
            LastKnownVelX = 0f;
            LastKnownVelY = 0f;
            LastKnownVelZ = 0f;
            LastKnownCoreHp = 0f;
            LastKnownMaxCoreHp = 0f;
            LastKnownMaxThermalRatio = 0f;
            Array.Clear(LastKnownArmorBytes, 0, LastKnownArmorBytes.Length);
            LastKnownArmorLen = 0;
            ResetTelemetryDelta();
        }
    }

    public static class TargetSelector
    {
        private struct Candidate
        {
            public float PlanarDistSq;
            public ulong StableId;
        }

        public static bool IsValidVisibleHostile(
            MatchState state,
            int observerContenderId,
            ObserverDetectionState? detection,
            ulong stableId,
            out TargetKind kind,
            out int entityId)
        {
            kind = TargetKind.None;
            entityId = -1;
            if (state is null || detection is null)
            {
                return false;
            }
            if (observerContenderId < 0 || observerContenderId >= state.Contenders.Count)
            {
                return false;
            }
            var obs = state.Contenders[observerContenderId];
            if (!obs.Alive)
            {
                return false;
            }
            if (!TargetStableIds.TryDecode(stableId, out kind, out entityId))
            {
                return false;
            }

            float maxRange = TargetLockState.GetEffectiveMaxTargetRangeM(state);
            float maxRangeSq = maxRange * maxRange;

            if (kind == TargetKind.Contender)
            {
                if (entityId < 0 || entityId >= state.Contenders.Count)
                {
                    return false;
                }
                if (entityId == observerContenderId || state.AreAllies(observerContenderId, entityId))
                {
                    return false;
                }
                var c = state.Contenders[entityId];
                if (!c.IsGroundedActive)
                {
                    return false;
                }
                float dx = c.X - obs.X;
                float dy = c.Y - obs.Y;
                float dz = c.Z - obs.Z;
                if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                {
                    return false;
                }
                return detection.TryGetContenderContact(c.Id, out var mem) && mem.VisibleToPlayer;
            }

            if (kind == TargetKind.Spectator)
            {
                var specs = state.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    var s = specs[i];
                    if (s.Id != entityId)
                    {
                        continue;
                    }
                    if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                    {
                        return false;
                    }
                    float dx = s.X - obs.X;
                    float dy = s.Y - obs.Y;
                    float dz = s.Z - obs.Z;
                    if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                    {
                        return false;
                    }
                    return detection.TryGetSpectatorContact(s.Id, out var smem) && smem.VisibleToPlayer;
                }
                return false;
            }

            return false;
        }

        public static ulong SelectUnderReticle(
            MatchState state,
            int observerContenderId,
            ObserverDetectionState? detection,
            Vector3 eyePos,
            Vector3 aimDir,
            float maxAngleDeg = TargetLockState.ReticleSelectConeDeg)
        {
            if (state is null || detection is null)
            {
                return 0;
            }
            if (observerContenderId < 0 || observerContenderId >= state.Contenders.Count)
            {
                return 0;
            }
            if (!state.Contenders[observerContenderId].Alive)
            {
                return 0;
            }

            float dirLenSq = aimDir.LengthSquared();
            if (!float.IsFinite(dirLenSq) || dirLenSq < 1e-6f)
            {
                return 0;
            }
            Vector3 normDir = aimDir / MathF.Sqrt(dirLenSq);
            float minCos = MathF.Cos(Math.Clamp(maxAngleDeg, 0.5f, 179f) * (MathF.PI / 180f));
            float maxRange = TargetLockState.GetEffectiveMaxTargetRangeM(state);
            float maxRangeSq = maxRange * maxRange;

            ulong bestId = 0;
            float bestDot = minCos;
            float bestDistSq = float.PositiveInfinity;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.Id == observerContenderId || !c.IsGroundedActive || state.AreAllies(observerContenderId, c.Id))
                {
                    continue;
                }
                if (!detection.TryGetContenderContact(c.Id, out var mem) || !mem.VisibleToPlayer)
                {
                    continue;
                }

                Vector3 tgtAim = new(c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec), c.Z);
                EvaluateConeCandidate(
                    eyePos,
                    normDir,
                    tgtAim,
                    TargetStableIds.ForContender(c.Id),
                    minCos,
                    maxRangeSq,
                    ref bestId,
                    ref bestDot,
                    ref bestDistSq);
            }

            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                if (!detection.TryGetSpectatorContact(s.Id, out var smem) || !smem.VisibleToPlayer)
                {
                    continue;
                }

                Vector3 tgtAim = new(s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec), s.Z);
                EvaluateConeCandidate(
                    eyePos,
                    normDir,
                    tgtAim,
                    TargetStableIds.ForSpectator(s.Id),
                    minCos,
                    maxRangeSq,
                    ref bestId,
                    ref bestDot,
                    ref bestDistSq);
            }

            return bestId;
        }

        public static ulong SelectNearest(
            MatchState state,
            int observerContenderId,
            ObserverDetectionState? detection,
            Vector3 observerPos)
        {
            if (state is null || detection is null)
            {
                return 0;
            }
            if (observerContenderId < 0 || observerContenderId >= state.Contenders.Count)
            {
                return 0;
            }
            if (!state.Contenders[observerContenderId].Alive)
            {
                return 0;
            }

            ulong bestId = 0;
            float bestDistSq = float.PositiveInfinity;
            float maxRange = TargetLockState.GetEffectiveMaxTargetRangeM(state);
            float maxRangeSq = maxRange * maxRange;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.Id == observerContenderId || !c.IsGroundedActive || state.AreAllies(observerContenderId, c.Id))
                {
                    continue;
                }
                if (!detection.TryGetContenderContact(c.Id, out var mem) || !mem.VisibleToPlayer)
                {
                    continue;
                }

                float dx = c.X - observerPos.X;
                float dy = c.Y - observerPos.Y;
                float dz = c.Z - observerPos.Z;
                if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                {
                    continue;
                }
                float d2 = dx * dx + dz * dz;
                ulong sid = TargetStableIds.ForContender(c.Id);
                if (d2 < bestDistSq || (d2 == bestDistSq && sid < bestId))
                {
                    bestDistSq = d2;
                    bestId = sid;
                }
            }

            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                if (!detection.TryGetSpectatorContact(s.Id, out var smem) || !smem.VisibleToPlayer)
                {
                    continue;
                }

                float dx = s.X - observerPos.X;
                float dy = s.Y - observerPos.Y;
                float dz = s.Z - observerPos.Z;
                if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                {
                    continue;
                }
                float d2 = dx * dx + dz * dz;
                ulong sid = TargetStableIds.ForSpectator(s.Id);
                if (d2 < bestDistSq || (d2 == bestDistSq && sid < bestId))
                {
                    bestDistSq = d2;
                    bestId = sid;
                }
            }

            return bestId;
        }

        public static ulong CycleTarget(
            MatchState state,
            int observerContenderId,
            ObserverDetectionState? detection,
            Vector3 observerPos,
            ulong currentStableId,
            int direction)
        {
            if (state is null || detection is null)
            {
                return 0;
            }
            if (observerContenderId < 0 || observerContenderId >= state.Contenders.Count)
            {
                return 0;
            }
            if (!state.Contenders[observerContenderId].Alive)
            {
                return 0;
            }

            Span<Candidate> candidates = stackalloc Candidate[72];
            int count = 0;
            float maxRange = TargetLockState.GetEffectiveMaxTargetRangeM(state);
            float maxRangeSq = maxRange * maxRange;

            for (int i = 0; i < state.Contenders.Count && count < candidates.Length; i++)
            {
                var c = state.Contenders[i];
                if (c.Id == observerContenderId || !c.IsGroundedActive || state.AreAllies(observerContenderId, c.Id))
                {
                    continue;
                }
                if (!detection.TryGetContenderContact(c.Id, out var mem) || !mem.VisibleToPlayer)
                {
                    continue;
                }

                float dx = c.X - observerPos.X;
                float dy = c.Y - observerPos.Y;
                float dz = c.Z - observerPos.Z;
                if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                {
                    continue;
                }
                candidates[count++] = new Candidate
                {
                    PlanarDistSq = dx * dx + dz * dz,
                    StableId = TargetStableIds.ForContender(c.Id)
                };
            }

            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count && count < candidates.Length; i++)
            {
                var s = specs[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                if (!detection.TryGetSpectatorContact(s.Id, out var smem) || !smem.VisibleToPlayer)
                {
                    continue;
                }

                float dx = s.X - observerPos.X;
                float dy = s.Y - observerPos.Y;
                float dz = s.Z - observerPos.Z;
                if (dx * dx + dy * dy + dz * dz > maxRangeSq)
                {
                    continue;
                }
                candidates[count++] = new Candidate
                {
                    PlanarDistSq = dx * dx + dz * dz,
                    StableId = TargetStableIds.ForSpectator(s.Id)
                };
            }

            if (count == 0)
            {
                return 0;
            }

            // Deterministic sort by (PlanarDistSq, StableId) ascending
            for (int i = 1; i < count; i++)
            {
                Candidate key = candidates[i];
                int j = i - 1;
                while (j >= 0 && CompareCandidates(candidates[j], key) > 0)
                {
                    candidates[j + 1] = candidates[j];
                    j--;
                }
                candidates[j + 1] = key;
            }

            int step = direction >= 0 ? 1 : -1;
            int currentIdx = -1;
            if (currentStableId != 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (candidates[i].StableId == currentStableId)
                    {
                        currentIdx = i;
                        break;
                    }
                }
            }

            if (currentIdx < 0)
            {
                return step > 0 ? candidates[0].StableId : candidates[count - 1].StableId;
            }

            int nextIdx = (currentIdx + step + count) % count;
            return candidates[nextIdx].StableId;
        }

        private static int CompareCandidates(in Candidate a, in Candidate b)
        {
            int cmp = a.PlanarDistSq.CompareTo(b.PlanarDistSq);
            return cmp != 0 ? cmp : a.StableId.CompareTo(b.StableId);
        }

        private static void EvaluateConeCandidate(
            Vector3 eyePos,
            Vector3 normDir,
            Vector3 tgtAim,
            ulong stableId,
            float minCos,
            float maxRangeSq,
            ref ulong bestId,
            ref float bestDot,
            ref float bestDistSq)
        {
            Vector3 delta = tgtAim - eyePos;
            float d2 = delta.LengthSquared();
            if (!float.IsFinite(d2) || d2 > maxRangeSq)
            {
                return;
            }
            if (d2 < 1e-4f)
            {
                if (bestId == 0 || d2 < bestDistSq || (d2 == bestDistSq && stableId < bestId))
                {
                    bestId = stableId;
                    bestDot = 1f;
                    bestDistSq = d2;
                }
                return;
            }

            float dot = Vector3.Dot(delta / MathF.Sqrt(d2), normDir);
            if (dot < minCos)
            {
                return;
            }

            if (bestId == 0 ||
                dot > bestDot + 1e-4f ||
                (MathF.Abs(dot - bestDot) <= 1e-4f && (d2 < bestDistSq || (d2 == bestDistSq && stableId < bestId))))
            {
                bestId = stableId;
                bestDot = dot;
                bestDistSq = d2;
            }
        }
    }

    public static class BallisticsMath
    {
        /// <summary>
        /// Closed-form quadratic first-order intercept solver (ported from Aetheria FireControl / CultMath).
        /// Returns false for HitscanBeam, non-positive projectileSpeed, out-of-range targets, or unreachable shots.
        /// </summary>
        public static bool TryComputeIntercept(
            OrdnanceMotion motion,
            Vector3 shooterPos,
            Vector3 shooterVel,
            float projectileSpeed,
            float weaponRange,
            Vector3 targetPos,
            Vector3 targetVel,
            out Vector3 interceptPos,
            out float timeOfFlight)
        {
            interceptPos = targetPos;
            timeOfFlight = 0f;

            if (motion == OrdnanceMotion.HitscanBeam ||
                motion == OrdnanceMotion.StationaryMine ||
                !float.IsFinite(projectileSpeed) ||
                projectileSpeed <= 0f)
            {
                return false;
            }

            Vector3 relPos = targetPos - shooterPos;
            Vector3 relVel = targetVel - shooterVel;
            float distSq = relPos.LengthSquared();
            if (!float.IsFinite(distSq))
            {
                return false;
            }

            if (weaponRange > 0f && float.IsFinite(weaponRange) && distSq > weaponRange * weaponRange)
            {
                return false;
            }

            float dist = MathF.Sqrt(distSq);
            if (dist < 1e-4f)
            {
                interceptPos = targetPos;
                timeOfFlight = 0f;
                return true;
            }

            float relVelSq = relVel.LengthSquared();
            if (!float.IsFinite(relVelSq))
            {
                return false;
            }

            float tof;
            if (relVelSq < 1e-6f)
            {
                tof = dist / projectileSpeed;
            }
            else
            {
                float a = relVelSq - projectileSpeed * projectileSpeed;
                float b = 2.0f * Vector3.Dot(relVel, relPos);
                float c = distSq;

                if (MathF.Abs(a) < 1e-3f)
                {
                    if (MathF.Abs(b) < 1e-5f)
                    {
                        return false;
                    }
                    float tLin = -c / b;
                    if (!float.IsFinite(tLin) || tLin < 0f)
                    {
                        return false;
                    }
                    tof = tLin;
                }
                else
                {
                    float det = b * b - 4.0f * a * c;
                    if (det < 0f)
                    {
                        return false;
                    }

                    float root = MathF.Sqrt(det);
                    float t1 = (-b + root) / (2.0f * a);
                    float t2 = (-b - root) / (2.0f * a);

                    if (t1 > 0f && t2 > 0f)
                    {
                        tof = MathF.Min(t1, t2);
                    }
                    else if (t1 > 0f)
                    {
                        tof = t1;
                    }
                    else if (t2 > 0f)
                    {
                        tof = t2;
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            if (!float.IsFinite(tof) || tof < 0f)
            {
                return false;
            }

            if (weaponRange > 0f && float.IsFinite(weaponRange))
            {
                float maxTof = weaponRange / projectileSpeed;
                if (tof > maxTof)
                {
                    tof = maxTof;
                }
            }

            interceptPos = targetPos + relVel * tof;
            timeOfFlight = tof;
            return true;
        }
    }
}
