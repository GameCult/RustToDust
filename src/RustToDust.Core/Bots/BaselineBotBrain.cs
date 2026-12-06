using System;
using System.Numerics;

namespace RustToDust.Core.Bots
{
    public sealed class BaselineBotBrain : IBotBrain
    {
        private readonly bool _disableScavenging;
        private PhysicalAimTracker _aimTracker;
        private float _scavengeCooldown;
        private string? _lastChassisId;
        private Vector3 _lastPos;
        private float _lastYaw;
        private bool _aimInitialized;

        public BaselineBotBrain(bool disableScavenging = false)
        {
            _disableScavenging = disableScavenging;
        }

        public string Id => "v0_baseline";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _aimTracker.Reset(0f);
            _scavengeCooldown = 0f;
            _lastChassisId = null;
            _lastPos = Vector3.Zero;
            _lastYaw = 0f;
            _aimInitialized = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseDiscontinuity = _aimInitialized &&
                (Vector3.DistanceSquared(obs.Self.Position, _lastPos) > 2.5f * 2.5f ||
                 MathF.Abs(MatchRules.NormalizeAngle(obs.Self.Yaw - _lastYaw)) > 0.25f);

            if (!_aimInitialized || obs.Self.InDropPod || poseDiscontinuity)
            {
                _aimTracker.Reset(obs.Self.Yaw);
                _aimInitialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
            }
            else if (!string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal))
            {
                _aimTracker.Reset(obs.Self.Yaw);
                _scavengeCooldown = 4.0f;
                _lastChassisId = obs.Self.Chassis.Id;
            }
            _lastPos = obs.Self.Position;
            _lastYaw = obs.Self.Yaw;

            if (obs.Self.InDropPod)
            {
                return DecideDropPod(in obs);
            }

            _scavengeCooldown = MathF.Max(0f, _scavengeCooldown - obs.Match.Dt);

            int? equipCargoIndex = null;
            string? equipHardpointId = null;
            if (obs.Cargo.Length > 0)
            {
                var hps = obs.Self.Chassis.Hardpoints;
                for (int c = obs.Cargo.Length - 1; c >= 0 && equipCargoIndex is null; c--)
                {
                    var item = obs.Cargo[c];
                    for (int h = 0; h < hps.Length; h++)
                    {
                        var hp = hps[h];
                        if (!ChassisGrid.CanFit(hp, item))
                        {
                            continue;
                        }

                        ModuleSpec? mountedSpec = FindMountedSpec(obs.Mounted, hp.Id);
                        if (mountedSpec is null || MatchRules.IsBetterModule(item, mountedSpec))
                        {
                            equipCargoIndex = c;
                            equipHardpointId = hp.Id;
                            break;
                        }
                    }
                }
            }

            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - 25f);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float distFromCenter = MathF.Sqrt(selfX * selfX + selfZ * selfZ);
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = distFromCenter > safeLimit;

            BotVisibleContender? target = null;
            float bestEnemyDistSq = 215f * 215f;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var other = ref obs.VisibleContenders[i];
                float dx = other.Position.X - selfX;
                float dz = other.Position.Z - selfZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestEnemyDistSq)
                {
                    bestEnemyDistSq = d2;
                    target = other;
                }
            }

            bool interactPickup = false;
            int? preferredSwapDropId = null;
            bool inStarter = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase);

            if (!hasGoal && !_disableScavenging && _scavengeCooldown <= 0f)
            {
                float scavengeRadius = (inStarter || CountMountedWeapons(obs.Mounted) < 2)
                    ? (obs.Match.MapKind == ArenaMapKind.Sion ? 340f : 260f)
                    : 140f;
                float scavengeRadiusSq = scavengeRadius * scavengeRadius;
                int currentUpgradeScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);

                BotVisibleDrop? bestDrop = null;
                float bestDropScore = float.PositiveInfinity;
                float bestDropDistSq = float.PositiveInfinity;

                for (int d = 0; d < obs.VisibleDrops.Length; d++)
                {
                    ref readonly var drop = ref obs.VisibleDrops[d];
                    if (drop.Chassis is not null && drop.ChassisUpgradeScore <= currentUpgradeScore)
                    {
                        continue;
                    }

                    float dx = drop.X - selfX;
                    float dz = drop.Z - selfZ;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > scavengeRadiusSq)
                    {
                        continue;
                    }

                    float dist = MathF.Sqrt(d2);
                    float score = (inStarter && drop.Chassis is not null) ? dist * 0.45f : dist;
                    if (score < bestDropScore)
                    {
                        bestDropScore = score;
                        bestDropDistSq = d2;
                        bestDrop = drop;
                    }
                }

                if (bestDrop.HasValue)
                {
                    var dropVal = bestDrop.Value;
                    bool pushScavenge;
                    if (!target.HasValue)
                    {
                        pushScavenge = true;
                    }
                    else
                    {
                        float enemyDist = MathF.Sqrt(bestEnemyDistSq);
                        if (inStarter && dropVal.Chassis is not null)
                        {
                            float dropDist = MathF.Sqrt(bestDropDistSq);
                            pushScavenge = dropDist < enemyDist * 0.85f || enemyDist > 65f;
                        }
                        else
                        {
                            pushScavenge = enemyDist > 65f;
                        }
                    }

                    if (pushScavenge)
                    {
                        goalX = dropVal.X;
                        goalZ = dropVal.Z;
                        hasGoal = true;
                    }

                    if (bestDropDistSq <= MatchState.PickupRadius * MatchState.PickupRadius)
                    {
                        interactPickup = true;
                        preferredSwapDropId = dropVal.DropId;
                        _scavengeCooldown = MathF.Max(_scavengeCooldown, 2.5f);
                    }
                }
            }

            if (target.HasValue)
            {
                var tgt = target.Value;
                if (!hasGoal)
                {
                    float dist = MathF.Sqrt(bestEnemyDistSq);
                    if (dist > 75f)
                    {
                        goalX = tgt.Position.X;
                        goalZ = tgt.Position.Z;
                    }
                    else
                    {
                        float tangentAngle = MathF.Atan2(selfZ - tgt.Position.Z, selfX - tgt.Position.X) + 0.7f;
                        goalX = tgt.Position.X + MathF.Cos(tangentAngle) * 52f;
                        goalZ = tgt.Position.Z + MathF.Sin(tangentAngle) * 52f;
                    }
                    hasGoal = true;
                }
            }
            else if (!hasGoal && obs.GunfirePings.Length > 0)
            {
                goalX = obs.GunfirePings[0].X;
                goalZ = obs.GunfirePings[0].Z;
                hasGoal = true;
            }

            if (!hasGoal)
            {
                float patrolAngle = obs.Self.SlotId * 0.9f + obs.Match.MatchTime * 0.12f;
                float r = MathF.Min(safeLimit * 0.65f, obs.Match.MapKind == ArenaMapKind.Sion ? 480f : 190f);
                goalX = MathF.Cos(patrolAngle) * r;
                goalZ = MathF.Sin(patrolAngle) * r;
            }

            float toGoalX = goalX - selfX;
            float toGoalZ = goalZ - selfZ;
            float desiredYaw = MathF.Atan2(toGoalX, toGoalZ);
            float yawError = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);

            float steer = Math.Clamp(yawError * 1.8f, -1f, 1f);
            float throttle = MathF.Abs(yawError) > 1.25f ? 0.35f : 0.85f;
            float verticalThrottle = 0f;

            if (obs.Self.Chassis.IsVtol)
            {
                float groundH = obs.World.SampleTerrainHeight(selfX, selfZ);
                float currentAgl = obs.Self.Position.Y - obs.Self.Chassis.HalfHeight - groundH;
                float desiredAgl = !target.HasValue
                    ? MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.6f, 22f)
                    : MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.45f, 14f + 4f * MathF.Sin(obs.Match.MatchTime * 0.9f + obs.Self.SlotId));
                verticalThrottle = Math.Clamp((desiredAgl - currentAgl) * 0.25f, -1f, 1f);
            }

            float shooterYawRate = steer * ComputeTurnRate(obs.Self.Chassis, obs.Self.LegIntegrity, obs.Mounted);
            float aiEyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);

            AimTrackerHelper.StepTrackedAim(
                ref _aimTracker,
                obs.Self.Chassis,
                obs.Self.CoreHp,
                obs.Self.MaxCoreHp,
                new Vector3(selfX, aiEyeY, selfZ),
                obs.Self.Yaw,
                obs.Self.Speed,
                shooterYawRate,
                target?.SlotId ?? -1,
                target?.AimPosition,
                target?.Velocity ?? Vector3.Zero,
                obs.Match.Dt,
                out float aimX,
                out float aimY,
                out float aimZ,
                out bool wantFire,
                maxFireRange: 165f);

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: verticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _aimTracker.DynamicSpreadRad,
                DiagnosticTargetContenderId: target?.SlotId);
        }

        private static BotDecision DecideDropPod(in BotObservation obs)
        {
            if (obs.Self.PodPhase != OrbitalPodPhase.Freefall)
            {
                return HoldPodCourse(in obs);
            }

            Vector3 podPos = obs.Self.PodPosition;
            if (obs.Self.SquadSize > 1 && obs.Self.PodLastAgl > 140f)
            {
                for (int i = 0; i < obs.Allies.Length; i++)
                {
                    ref readonly var ally = ref obs.Allies[i];
                    if (!ally.IsSquadLeader || !ally.InDropPod || ally.PodPhase != OrbitalPodPhase.Freefall || ally.PodLastAgl <= 140f)
                    {
                        continue;
                    }

                    Vector2 fwd = ally.PodLookForward;
                    if (fwd.LengthSquared() < 1e-4f)
                    {
                        fwd = new Vector2(MathF.Sin(ally.PodYaw), MathF.Cos(ally.PodYaw));
                    }
                    else
                    {
                        fwd = Vector2.Normalize(fwd);
                    }
                    Vector2 right = new(-fwd.Y, fwd.X);
                    var (fwdOff, sideOff, _) = MatchState.GetSquadFormationOffset(obs.Self.SquadRank);
                    float relFwd = fwdOff - 8f;
                    float formWorldX = fwd.X * relFwd + right.X * sideOff;
                    float formWorldZ = fwd.Y * relFwd + right.Y * sideOff;

                    float tx = ally.PodPosition.X + formWorldX;
                    float tz = ally.PodPosition.Z + formWorldZ;
                    float fdx = tx - podPos.X;
                    float fdz = tz - podPos.Z;
                    float fDist = MathF.Sqrt(fdx * fdx + fdz * fdz);
                    if (fDist > 1.5f)
                    {
                        return new BotDecision(
                            Throttle: Math.Clamp(fDist * 0.08f, 0f, 1f),
                            Steer: 0f,
                            AimWorldX: tx,
                            AimWorldZ: tz,
                            Fire: false);
                    }

                    return HoldPodCourse(in obs);
                }
            }

            float goalX = 0f;
            float goalZ = 0f;
            bool hasGoal = false;
            bool urgentSplit = false;
            float safeLimit = MathF.Max(40f, obs.Match.SafeRingRadius - 35f);
            float distFromCenter = MathF.Sqrt(podPos.X * podPos.X + podPos.Z * podPos.Z);

            if (obs.Self.SquadSize > 1)
            {
                bool tooCloseNow = IsTooCloseToSquadmate(in obs, podPos.X, podPos.Z, 15.5f, out float repulseX, out float repulseZ);
                float predX = podPos.X + obs.Self.PodVelocity.X * 0.65f;
                float predZ = podPos.Z + obs.Self.PodVelocity.Z * 0.65f;
                bool tooClosePred = !tooCloseNow && IsTooCloseToSquadmate(in obs, predX, predZ, 15.0f, out repulseX, out repulseZ, lookaheadSec: 0.65f);
                bool tooCloseToAlly = tooCloseNow || tooClosePred;

                float footRadius = OrbitalPodPreset.GetContender(obs.Match.MapKind).PodFootRadius;
                bool overInvalidBuilding = !obs.Self.AllowFlatRoofLanding && obs.World.IsPointBlocked(podPos.X, podPos.Z, footRadius);
                if (tooCloseToAlly || overInvalidBuilding)
                {
                    urgentSplit = tooCloseToAlly;
                    float seekX = tooCloseToAlly ? repulseX : podPos.X;
                    float seekZ = tooCloseToAlly ? repulseZ : podPos.Z;
                    var (cx, cz) = FindClearDropPoint(in obs, seekX, seekZ, 4.5f, 15.5f);
                    goalX = cx;
                    goalZ = cz;
                    hasGoal = true;
                }
            }

            if (!hasGoal && distFromCenter > safeLimit)
            {
                goalX = obs.Match.SafeRingCenterX;
                goalZ = obs.Match.SafeRingCenterZ;
                hasGoal = true;
            }
            else if (!hasGoal)
            {
                float bestSq = 180f * 180f;
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly var d = ref obs.VisibleDrops[i];
                    if (obs.Self.SquadSize > 1 &&
                        (IsTooCloseToSquadmate(in obs, d.X, d.Z, 16.0f, out _, out _) ||
                         IsGroundDropClaimedBySquadmate(in obs, d.X, d.Z)))
                    {
                        continue;
                    }

                    float dx = d.X - podPos.X;
                    float dz = d.Z - podPos.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < bestSq)
                    {
                        bestSq = d2;
                        goalX = d.X;
                        goalZ = d.Z;
                        hasGoal = true;
                    }
                }
            }

            if (hasGoal)
            {
                float dx = goalX - podPos.X;
                float dz = goalZ - podPos.Z;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                float minLen = urgentSplit ? 0.5f : 4f;
                if (len > minLen)
                {
                    float throttle = urgentSplit
                        ? Math.Clamp(len * 0.15f, 0.5f, 1.0f)
                        : Math.Clamp(len * 0.035f, 0.2f, 0.55f);
                    return new BotDecision(
                        Throttle: throttle,
                        Steer: 0f,
                        AimWorldX: goalX,
                        AimWorldZ: goalZ,
                        Fire: false);
                }
            }

            return HoldPodCourse(in obs);
        }

        private static BotDecision HoldPodCourse(in BotObservation obs)
        {
            Vector3 podPos = obs.Self.PodPosition;
            Vector2 fwd = obs.Self.PodLookForward;
            if (fwd.LengthSquared() < 1e-4f)
            {
                fwd = new Vector2(MathF.Sin(obs.Self.PodYaw), MathF.Cos(obs.Self.PodYaw));
            }
            else
            {
                fwd = Vector2.Normalize(fwd);
            }
            return new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: podPos.X + fwd.X * 10f,
                AimWorldZ: podPos.Z + fwd.Y * 10f,
                Fire: false);
        }

        private static bool IsTooCloseToSquadmate(
            in BotObservation obs,
            float x,
            float z,
            float minSepM,
            out float escapeX,
            out float escapeZ,
            float lookaheadSec = 0f)
        {
            escapeX = x;
            escapeZ = z;
            float minSepSq = minSepM * minSepM;
            bool any = false;
            int closeCount = 0;
            float sumRx = 0f;
            float sumRz = 0f;
            float singleOtherX = x;
            float singleOtherZ = z;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                float ox = ally.InDropPod ? ally.PodPosition.X + ally.PodVelocity.X * lookaheadSec : ally.Position.X;
                float oz = ally.InDropPod ? ally.PodPosition.Z + ally.PodVelocity.Z * lookaheadSec : ally.Position.Z;

                float dx = x - ox;
                float dz = z - oz;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSepSq)
                {
                    float dist = MathF.Sqrt(d2);
                    float nx = dist > 0.1f ? dx / dist : MathF.Cos((obs.Self.SlotId + ally.SlotId + 1) * 2.1f);
                    float nz = dist > 0.1f ? dz / dist : MathF.Sin((obs.Self.SlotId + ally.SlotId + 1) * 2.1f);
                    float weight = MathF.Max(1f, minSepM - dist + 2f);
                    sumRx += nx * weight;
                    sumRz += nz * weight;
                    singleOtherX = ox;
                    singleOtherZ = oz;
                    closeCount++;
                    any = true;
                }
            }

            if (any)
            {
                float rLen = MathF.Sqrt(sumRx * sumRx + sumRz * sumRz);
                float rx = rLen > 1e-4f ? sumRx / rLen : MathF.Cos(obs.Self.SlotId * 2.1f);
                float rz = rLen > 1e-4f ? sumRz / rLen : MathF.Sin(obs.Self.SlotId * 2.1f);
                float anchorX = closeCount == 1 ? singleOtherX : x;
                float anchorZ = closeCount == 1 ? singleOtherZ : z;
                escapeX = anchorX + rx * (minSepM + 4.5f);
                escapeZ = anchorZ + rz * (minSepM + 4.5f);
            }
            return any;
        }

        private static bool IsGroundDropClaimedBySquadmate(in BotObservation obs, float dropX, float dropZ)
        {
            float selfDx = dropX - obs.Self.PodPosition.X;
            float selfDz = dropZ - obs.Self.PodPosition.Z;
            float selfDistSq = selfDx * selfDx + selfDz * selfDz;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (!ally.InDropPod)
                {
                    continue;
                }
                float odx = dropX - ally.PodPosition.X;
                float odz = dropZ - ally.PodPosition.Z;
                float otherDistSq = odx * odx + odz * odz;
                if (otherDistSq < selfDistSq - 1e-2f ||
                    (MathF.Abs(otherDistSq - selfDistSq) <= 1e-2f && ally.SlotId < obs.Self.SlotId))
                {
                    return true;
                }
            }
            return false;
        }

        private static (float X, float Z) FindClearDropPoint(
            in BotObservation obs,
            float targetX,
            float targetZ,
            float pad,
            float minSepM)
        {
            float maxB = obs.Match.ArenaHalfExtent - 28f;
            float bx = Math.Clamp(targetX, -maxB, maxB);
            float bz = Math.Clamp(targetZ, -maxB, maxB);
            if (!IsTooCloseToSquadmate(in obs, bx, bz, minSepM, out _, out _) &&
                !obs.World.IsPointBlocked(bx, bz, pad))
            {
                return (bx, bz);
            }

            float baseAngle = obs.Self.SlotId * 2.1f;
            float[] radii = { 16f, 24f, 34f, 46f, 60f };
            for (int rIdx = 0; rIdx < radii.Length; rIdx++)
            {
                float radius = radii[rIdx];
                for (int k = 0; k < 12; k++)
                {
                    float ang = baseAngle + k * (MathF.Tau / 12f);
                    float cx = Math.Clamp(targetX + MathF.Cos(ang) * radius, -maxB, maxB);
                    float cz = Math.Clamp(targetZ + MathF.Sin(ang) * radius, -maxB, maxB);
                    if (!IsTooCloseToSquadmate(in obs, cx, cz, minSepM, out _, out _) &&
                        !obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        return (cx, cz);
                    }
                }
            }

            return (bx, bz);
        }

        private static ModuleSpec? FindMountedSpec(ReadOnlySpan<BotMountedSlot> mounted, string hardpointId)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                if (string.Equals(mounted[i].HardpointId, hardpointId, StringComparison.Ordinal))
                {
                    return mounted[i].Spec;
                }
            }
            return null;
        }

        private static int CountMountedWeapons(ReadOnlySpan<BotMountedSlot> mounted)
        {
            int count = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        private static float ComputeTurnRate(ChassisSpec spec, float legIntegrity, ReadOnlySpan<BotMountedSlot> mounted)
        {
            float bonus = 0f;
            float enginePerfSum = 0f;
            int engineCount = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    bonus += m.Spec.TurnBonus * m.CurrentPerformance;
                    enginePerfSum += m.CurrentPerformance;
                    engineCount++;
                }
            }
            float baseFactor = engineCount > 0 ? Math.Clamp(enginePerfSum / engineCount, 0.35f, 1f) : 0.5f;
            return (spec.BaseTurnRate * baseFactor + bonus) * (0.5f + 0.5f * legIntegrity);
        }
    }
}
