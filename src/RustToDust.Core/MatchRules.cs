using System;
using System.Numerics;

namespace RustToDust.Core
{
    public delegate bool LineOfSightCheck(float ax, float ay, float az, float bx, float by, float bz);

    public struct PhysicalAimTracker
    {
        public float AimYawWorld;
        public float AimPitchRad;
        public bool HasTarget;
        public int TargetId;
        public float EstPosX;
        public float EstPosY;
        public float EstPosZ;
        public float EstVelX;
        public float EstVelY;
        public float EstVelZ;
        public float PrevSampleX;
        public float PrevSampleY;
        public float PrevSampleZ;
        public bool HasPrevSample;
        public float DynamicSpreadRad;

        public void Reset(float yaw)
        {
            AimYawWorld = MatchRules.NormalizeAngle(yaw);
            AimPitchRad = 0f;
            HasTarget = false;
            TargetId = -1;
            EstPosX = 0f;
            EstPosY = 0f;
            EstPosZ = 0f;
            EstVelX = 0f;
            EstVelY = 0f;
            EstVelZ = 0f;
            PrevSampleX = 0f;
            PrevSampleY = 0f;
            PrevSampleZ = 0f;
            HasPrevSample = false;
            DynamicSpreadRad = 0.012f;
        }
    }

    public static class AimTrackerHelper
    {
        private const float TauVel = 0.38f;
        private const float TauPos = 0.16f;

        public static void StepTrackedAim(
            ref PhysicalAimTracker tracker,
            ChassisGrid shooterGrid,
            Vector3 shooterEyePos,
            float shooterYaw,
            float shooterSpeed,
            float shooterYawRate,
            ContenderState? target,
            float dt,
            out float aimX,
            out float aimY,
            out float aimZ,
            out bool wantFire,
            float maxFireRange = 165f)
        {
            float coreRatio = shooterGrid.MaxCoreHp > 0f
                ? Math.Clamp(shooterGrid.CoreHp / shooterGrid.MaxCoreHp, 0f, 1f)
                : 1f;
            float healthRatio = 0.5f + 0.5f * coreRatio;
            var spec = shooterGrid.Spec;
            float yawDegS = Math.Clamp(185f - spec.MassKg * 0.022f, 65f, 165f) * healthRatio;
            float pitchDegS = Math.Clamp(135f - spec.MassKg * 0.015f, 52f, 120f) * healthRatio;
            const float degToRad = MathF.PI / 180f;
            float yawRadS = yawDegS * degToRad;
            float pitchRadS = pitchDegS * degToRad;
            float safeDt = MathF.Max(1e-4f, dt);

            if (target is null)
            {
                tracker.HasTarget = false;
                tracker.TargetId = -1;
                tracker.HasPrevSample = false;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                tracker.DynamicSpreadRad = 0.012f;

                float yawDiff = MatchRules.NormalizeAngle(shooterYaw - tracker.AimYawWorld);
                float maxYawStep = yawRadS * 0.45f * safeDt;
                tracker.AimYawWorld = MatchRules.NormalizeAngle(
                    tracker.AimYawWorld + Math.Clamp(yawDiff, -maxYawStep, maxYawStep));

                float pitchDiff = 0f - tracker.AimPitchRad;
                float maxPitchStep = pitchRadS * 0.45f * safeDt;
                tracker.AimPitchRad = Math.Clamp(
                    tracker.AimPitchRad + Math.Clamp(pitchDiff, -maxPitchStep, maxPitchStep),
                    -1.25f,
                    1.35f);

                float cosP = MathF.Cos(tracker.AimPitchRad);
                Vector3 idleDir = new Vector3(
                    MathF.Sin(tracker.AimYawWorld) * cosP,
                    MathF.Sin(tracker.AimPitchRad),
                    MathF.Cos(tracker.AimYawWorld) * cosP);
                Vector3 idlePt = shooterEyePos + idleDir * 25f;
                aimX = idlePt.X;
                aimY = idlePt.Y;
                aimZ = idlePt.Z;
                wantFire = false;
                return;
            }

            Vector3 targetPos = new Vector3(
                target.X,
                MatchRules.GetTargetAimY(target.Y, target.Grid.Spec),
                target.Z);

            if (!tracker.HasTarget || tracker.TargetId != target.Id || !tracker.HasPrevSample)
            {
                tracker.HasTarget = true;
                tracker.TargetId = target.Id;
                tracker.EstPosX = targetPos.X;
                tracker.EstPosY = targetPos.Y;
                tracker.EstPosZ = targetPos.Z;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                tracker.PrevSampleX = targetPos.X;
                tracker.PrevSampleY = targetPos.Y;
                tracker.PrevSampleZ = targetPos.Z;
                tracker.HasPrevSample = true;
            }
            else
            {
                float alphaVel = 1f - MathF.Exp(-safeDt / TauVel);
                float alphaPos = 1f - MathF.Exp(-safeDt / TauPos);
                Vector3 prevSample = new Vector3(tracker.PrevSampleX, tracker.PrevSampleY, tracker.PrevSampleZ);
                Vector3 rawObsVel = (targetPos - prevSample) / safeDt;
                Vector3 obsVel = new Vector3(
                    Math.Clamp(rawObsVel.X, -70f, 70f),
                    Math.Clamp(rawObsVel.Y, -70f, 70f),
                    Math.Clamp(rawObsVel.Z, -70f, 70f));
                tracker.PrevSampleX = targetPos.X;
                tracker.PrevSampleY = targetPos.Y;
                tracker.PrevSampleZ = targetPos.Z;

                Vector3 estVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
                estVel += (obsVel - estVel) * alphaVel;
                Vector3 estPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ);
                estPos = Vector3.Lerp(estPos + estVel * safeDt, targetPos, alphaPos);

                tracker.EstVelX = estVel.X;
                tracker.EstVelY = estVel.Y;
                tracker.EstVelZ = estVel.Z;
                tracker.EstPosX = estPos.X;
                tracker.EstPosY = estPos.Y;
                tracker.EstPosZ = estPos.Z;
            }

            Vector3 toActual = targetPos - shooterEyePos;
            float dist = toActual.Length();
            float leadTime = 0.22f * Math.Clamp(dist / 120f, 0f, 1f);
            Vector3 leadPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ) +
                              new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ) * leadTime;

            Vector3 toLead = leadPos - shooterEyePos;
            float leadHoriz = MathF.Sqrt(toLead.X * toLead.X + toLead.Z * toLead.Z);
            float desiredYaw = leadHoriz > 1e-4f ? MathF.Atan2(toLead.X, toLead.Z) : tracker.AimYawWorld;
            float desiredPitch = Math.Clamp(MathF.Atan2(toLead.Y, MathF.Max(1e-3f, leadHoriz)), -1.25f, 1.35f);

            float yawStep = yawRadS * safeDt;
            float yawErr = MatchRules.NormalizeAngle(desiredYaw - tracker.AimYawWorld);
            tracker.AimYawWorld = MatchRules.NormalizeAngle(
                tracker.AimYawWorld + Math.Clamp(yawErr, -yawStep, yawStep));

            float pitchStep = pitchRadS * safeDt;
            float pitchErr = desiredPitch - tracker.AimPitchRad;
            tracker.AimPitchRad = Math.Clamp(
                tracker.AimPitchRad + Math.Clamp(pitchErr, -pitchStep, pitchStep),
                -1.25f,
                1.35f);

            float cosPitch = MathF.Cos(tracker.AimPitchRad);
            Vector3 slewedDir = new Vector3(
                MathF.Sin(tracker.AimYawWorld) * cosPitch,
                MathF.Sin(tracker.AimPitchRad),
                MathF.Cos(tracker.AimYawWorld) * cosPitch);

            float rayDist = MathF.Max(10f, dist);
            Vector3 aimPt = shooterEyePos + slewedDir * rayDist;
            aimX = aimPt.X;
            aimY = aimPt.Y;
            aimZ = aimPt.Z;

            Vector3 actualDir = dist > 1e-4f ? toActual / dist : slewedDir;
            float angErr = MathF.Acos(Math.Clamp(Vector3.Dot(slewedDir, actualDir), -1f, 1f));

            Vector3 targetVel = new Vector3(target.VelX, target.VelY, target.VelZ);
            if (targetVel.LengthSquared() < 1e-4f)
            {
                targetVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
            }
            Vector3 perpVel = targetVel - actualDir * Vector3.Dot(targetVel, actualDir);
            float vPerp = perpVel.Length();
            float crossOmega = vPerp / MathF.Max(8f, dist);

            tracker.DynamicSpreadRad = Math.Clamp(
                0.012f + crossOmega * 0.18f + shooterSpeed * 0.0012f + MathF.Abs(shooterYawRate) * 0.032f,
                0.010f,
                0.145f);

            wantFire = dist <= maxFireRange && angErr <= 0.24f;
        }
    }

    public static class MatchRules
    {
        public const float VtolMinClearanceAgl = 2.5f;

        public static float GetRideHeight(ChassisSpec spec)
        {
            if (!spec.IsWalker)
            {
                return spec.HalfHeight;
            }
            var geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            float scale = geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / geom.ModelHalfHeight : 1f;
            return geom.ModelRideHeight * scale;
        }

        public static float GetPhysicsHalfHeight(ChassisSpec spec) =>
            spec.IsWalker ? GetRideHeight(spec) : spec.HalfHeight;

        public static float GetObserverEyeY(float y, ChassisSpec spec) =>
            (y - GetRideHeight(spec)) + spec.HalfHeight * 2.4f;

        public static float GetTargetAimY(float y, ChassisSpec spec) =>
            (y - GetRideHeight(spec)) + spec.HalfHeight * 1.35f;

        public static float GetObserverEyeY(float y, float halfHeight, float rideHeight) =>
            (y - rideHeight) + halfHeight * 2.4f;

        public static float GetTargetAimY(float y, float halfHeight, float rideHeight) =>
            (y - rideHeight) + halfHeight * 1.35f;

        public static float GetObserverEyeY(float y, float halfHeight) => y + halfHeight * 1.4f;
        public static float GetTargetAimY(float y, float halfHeight) => y + halfHeight * 0.35f;

        public static (float MinPitchDeg, float MaxPitchDeg) GetEffectivePitchArc(HardpointSpec hp, ModuleSpec? mod)
        {
            if (mod is not null && mod.IsWideArc)
            {
                return (MathF.Min(hp.MinPitchDeg, mod.MinPitchDeg), MathF.Max(hp.MaxPitchDeg, mod.MaxPitchDeg));
            }
            if (hp.IsWideArc)
            {
                return (MathF.Min(hp.MinPitchDeg, -10f), MathF.Max(hp.MaxPitchDeg, 85f));
            }
            return (hp.MinPitchDeg, hp.MaxPitchDeg);
        }

        public static float ComputeLocalPitchDeg(Vector3 aimDelta, Quaternion chassisQuat)
        {
            Vector3 local = Vector3.Transform(aimDelta, Quaternion.Conjugate(chassisQuat));
            float horiz = MathF.Sqrt(local.X * local.X + local.Z * local.Z);
            return MathF.Atan2(local.Y, horiz) * (180f / MathF.PI);
        }

        public static float NormalizeAngle(float rad)
        {
            if (!float.IsFinite(rad))
            {
                return 0f;
            }
            rad = MathF.IEEERemainder(rad, MathF.Tau);
            if (rad > MathF.PI) rad -= MathF.Tau;
            if (rad < -MathF.PI) rad += MathF.Tau;
            return rad;
        }

        public static void ApplyHumanInput(MatchState state, int contenderId, in PlayerInput input)
        {
            if (contenderId < 0 || contenderId >= state.Contenders.Count)
            {
                return;
            }

            var human = state.Contenders[contenderId];
            if (!human.Alive)
            {
                human.ThrottleCmd = 0f;
                human.SteerCmd = 0f;
                human.VerticalThrottleCmd = 0f;
                human.FireCmd = false;
                human.BrakeCmd = true;
                return;
            }

            if (human.IsInDropPod)
            {
                human.ThrottleCmd = Math.Clamp(input.Throttle, -1f, 1f);
                human.SteerCmd = Math.Clamp(input.Steer, -1f, 1f);
                human.VerticalThrottleCmd = 0f;
                human.AimX = float.IsFinite(input.AimWorldX) ? input.AimWorldX : human.AimX;
                human.AimY = float.IsFinite(input.AimWorldY) ? input.AimWorldY : float.NaN;
                human.AimZ = float.IsFinite(input.AimWorldZ) ? input.AimWorldZ : human.AimZ;
                human.FireCmd = false;
                human.BrakeCmd = false;
                state.OrbitalDrop.ApplyPlayerSteerInput(human);
                return;
            }

            human.ThrottleCmd = Math.Clamp(input.Throttle, -1f, 1f);
            human.SteerCmd = Math.Clamp(input.Steer, -1f, 1f);
            human.VerticalThrottleCmd = Math.Clamp(input.VerticalThrottle, -1f, 1f);
            human.AimX = float.IsFinite(input.AimWorldX) ? input.AimWorldX : human.AimX;
            human.AimY = float.IsFinite(input.AimWorldY) ? input.AimWorldY : float.NaN;
            human.AimZ = float.IsFinite(input.AimWorldZ) ? input.AimWorldZ : human.AimZ;
            human.FireCmd = input.Fire;
            human.BrakeCmd = input.Brake;

            if (input.InteractPickup)
            {
                state.TryInteractNearestDrop(contenderId);
            }
        }

        public static void UpdateAiContenders(MatchState state, float dt, LineOfSightCheck? hasLos = null)
        {
            float safeLimit = MathF.Max(30f, state.Spectators.SafeRadius - 25f);

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var ai = state.Contenders[i];
                if (ai.IsHuman)
                {
                    continue;
                }
                if (ai.IsInDropPod)
                {
                    ai.FireCmd = false;
                    state.OrbitalDrop.UpdateAiPodSteering(ai);
                    continue;
                }
                if (!ai.IsGroundedActive)
                {
                    continue;
                }

                ai.AiScavengeCooldown = MathF.Max(0f, ai.AiScavengeCooldown - dt);
                AutoEquipAiCargo(state, ai);

                float distFromCenter = MathF.Sqrt(ai.X * ai.X + ai.Z * ai.Z);
                float goalX = 0f;
                float goalZ = 0f;
                bool hasGoal = false;

                // 1. Stay inside the shrinking Safe Circle
                if (distFromCenter > safeLimit)
                {
                    goalX = 0f;
                    goalZ = 0f;
                    hasGoal = true;
                }

                // 2. Find nearest hostile contender with actual live line-of-sight
                ContenderState? target = null;
                float bestEnemyDistSq = 215f * 215f;
                float aiEyeY = GetObserverEyeY(ai.Y, ai.Grid.Spec);
                for (int j = 0; j < state.Contenders.Count; j++)
                {
                    var other = state.Contenders[j];
                    if (other.Id == ai.Id || state.AreAllies(ai.Id, other.Id) || !other.IsGroundedActive)
                    {
                        continue;
                    }

                    float dx = other.X - ai.X;
                    float dz = other.Z - ai.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 >= bestEnemyDistSq)
                    {
                        continue;
                    }

                    if (hasLos is not null &&
                        !hasLos(ai.X, aiEyeY, ai.Z, other.X, GetTargetAimY(other.Y, other.Grid.Spec), other.Z))
                    {
                        continue;
                    }

                    bestEnemyDistSq = d2;
                    target = other;
                }
                ai.AiTargetContenderId = target?.Id;

                // 3. Scavenge nearby chassis & module upgrades
                bool inStarter = string.Equals(ai.Grid.Spec.Id, "jackal", StringComparison.OrdinalIgnoreCase);
                if (!hasGoal && ai.AiScavengeCooldown <= 0f)
                {
                    float scavengeRadius = (inStarter || CountMountedWeapons(ai.Grid) < 2)
                        ? (state.MapKind == ArenaMapKind.Sion ? 340f : 260f)
                        : 140f;
                    float scavengeRadiusSq = scavengeRadius * scavengeRadius;
                    int currentUpgradeScore = Catalog.GetChassisUpgradeScore(ai.Grid.Spec);

                    GroundDrop? bestDrop = null;
                    float bestDropScore = float.PositiveInfinity;
                    float bestDropDistSq = float.PositiveInfinity;
                    for (int d = 0; d < state.GroundDrops.Count; d++)
                    {
                        var drop = state.GroundDrops[d];
                        if (drop.PickedUp)
                        {
                            continue;
                        }

                        if (drop.Chassis is not null &&
                            Catalog.GetChassisUpgradeScore(drop.Chassis) <= currentUpgradeScore)
                        {
                            continue;
                        }

                        float dx = drop.X - ai.X;
                        float dz = drop.Z - ai.Z;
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

                    if (bestDrop is not null)
                    {
                        bool pushScavenge;
                        if (target is null)
                        {
                            pushScavenge = true;
                        }
                        else
                        {
                            float enemyDist = MathF.Sqrt(bestEnemyDistSq);
                            if (inStarter)
                            {
                                if (bestDrop.Chassis is not null)
                                {
                                    float dropDist = MathF.Sqrt(bestDropDistSq);
                                    pushScavenge = dropDist < enemyDist * 0.85f || enemyDist > 65f;
                                }
                                else
                                {
                                    pushScavenge = enemyDist > 65f;
                                }
                            }
                            else
                            {
                                pushScavenge = enemyDist > 65f;
                            }
                        }

                        if (pushScavenge)
                        {
                            goalX = bestDrop.X;
                            goalZ = bestDrop.Z;
                            hasGoal = true;
                        }

                        if (bestDropDistSq <= MatchState.PickupRadius * MatchState.PickupRadius)
                        {
                            if (bestDrop.Module is not null)
                            {
                                state.TryPickupNearbyModule(ai.Id);
                            }
                            else if (bestDrop.Chassis is not null)
                            {
                                state.TrySwapNearbyChassis(ai.Id, bestDrop.Id);
                            }
                            ai.AiScavengeCooldown = MathF.Max(ai.AiScavengeCooldown, 2.5f);
                        }
                    }
                }

                // 4. Combat or third-party gunfire investigation
                if (target is not null)
                {
                    float dist = MathF.Sqrt(bestEnemyDistSq);
                    if (!hasGoal)
                    {
                        if (dist > 75f)
                        {
                            goalX = target.X;
                            goalZ = target.Z;
                        }
                        else
                        {
                            // Orbit target instead of ramming headlong
                            float tangentAngle = MathF.Atan2(ai.Z - target.Z, ai.X - target.X) + 0.7f;
                            goalX = target.X + MathF.Cos(tangentAngle) * 52f;
                            goalZ = target.Z + MathF.Sin(tangentAngle) * 52f;
                        }
                        hasGoal = true;
                    }
                }
                else if (!hasGoal && state.LastGunfireX.HasValue && state.LastGunfireZ.HasValue &&
                         state.Time - state.LastGunfireTime < 12f)
                {
                    float gdx = state.LastGunfireX.Value - ai.X;
                    float gdz = state.LastGunfireZ.Value - ai.Z;
                    if (gdx * gdx + gdz * gdz <= 340f * 340f)
                    {
                        goalX = state.LastGunfireX.Value;
                        goalZ = state.LastGunfireZ.Value;
                        hasGoal = true;
                    }
                }

                if (!hasGoal)
                {
                    float patrolAngle = ai.Id * 0.9f + state.Time * 0.12f;
                    float r = MathF.Min(safeLimit * 0.65f, state.MapKind == ArenaMapKind.Sion ? 480f : 190f);
                    goalX = MathF.Cos(patrolAngle) * r;
                    goalZ = MathF.Sin(patrolAngle) * r;
                }

                float toGoalX = goalX - ai.X;
                float toGoalZ = goalZ - ai.Z;
                float desiredYaw = MathF.Atan2(toGoalX, toGoalZ);
                float yawError = NormalizeAngle(desiredYaw - ai.Yaw);

                ai.SteerCmd = Math.Clamp(yawError * 1.8f, -1f, 1f);
                ai.ThrottleCmd = MathF.Abs(yawError) > 1.25f ? 0.35f : 0.85f;
                ai.BrakeCmd = false;
                if (ai.Grid.Spec.IsVtol)
                {
                    float groundH = state.Terrain.SampleHeight(ai.X, ai.Z);
                    float currentAgl = ai.Y - ai.Grid.Spec.HalfHeight - groundH;
                    float desiredAgl = target is null
                        ? MathF.Min(ai.Grid.Spec.HoverMaxAltitudeM * 0.6f, 22f)
                        : MathF.Min(ai.Grid.Spec.HoverMaxAltitudeM * 0.45f, 14f + 4f * MathF.Sin(state.Time * 0.9f + ai.Id));
                    ai.VerticalThrottleCmd = Math.Clamp((desiredAgl - currentAgl) * 0.25f, -1f, 1f);
                }
                else
                {
                    ai.VerticalThrottleCmd = 0f;
                }

                float shooterYawRate = ai.SteerCmd * ai.Grid.ComputeTurnRate();
                AimTrackerHelper.StepTrackedAim(
                    ref ai.AimTracker,
                    ai.Grid,
                    new Vector3(ai.X, aiEyeY, ai.Z),
                    ai.Yaw,
                    ai.Speed,
                    shooterYawRate,
                    target,
                    dt,
                    out float aimX,
                    out float aimY,
                    out float aimZ,
                    out bool wantFire,
                    maxFireRange: 165f);

                ai.AimX = aimX;
                ai.AimY = aimY;
                ai.AimZ = aimZ;
                ai.AiAimSpreadRad = ai.AimTracker.DynamicSpreadRad;
                ai.FireCmd = wantFire;
            }
        }

        private static int CountMountedWeapons(ChassisGrid grid)
        {
            int count = 0;
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                if (grid.Mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        public static void ComputeSpectatorBehavior(
            SpectatorState spec,
            MatchState state,
            out float goalX,
            out float goalZ,
            out float aimX,
            out float aimZ,
            out bool shouldFire,
            float dt = 1f / 60f)
        {
            float specEyeY = GetObserverEyeY(spec.Y, spec.Grid.Spec);
            if (spec.Stance == SpectatorStance.Neutral || !spec.TargetContenderId.HasValue)
            {
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out float idleAimX,
                    out float idleAimY,
                    out float idleAimZ,
                    out _);
                spec.AimX = idleAimX;
                spec.AimY = idleAimY;
                spec.AimZ = idleAimZ;
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = 0f;
                aimZ = 0f;
                shouldFire = false;
                return;
            }

            ContenderState? target = null;
            int targetId = spec.TargetContenderId.Value;
            if (targetId >= 0 && targetId < state.Contenders.Count)
            {
                target = state.Contenders[targetId];
            }

            if (target is null || !target.Alive)
            {
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out float idleAimX,
                    out float idleAimY,
                    out float idleAimZ,
                    out _);
                spec.AimX = idleAimX;
                spec.AimY = idleAimY;
                spec.AimZ = idleAimZ;
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = 0f;
                aimZ = 0f;
                shouldFire = false;
                return;
            }

            // Occluded behind terrain/cover: never shoot through rock! Never fall back to live target.X/Z while occluded.
            if (!spec.HasTargetLos)
            {
                shouldFire = false;
                bool hasMemory = spec.TimeSinceLastSeen < SpectatorRing.TargetMemoryDuration;
                float focusX = spec.LastKnownTargetX;
                float focusZ = spec.LastKnownTargetZ;
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out _,
                    out float occAimY,
                    out _,
                    out _);
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = focusX;
                aimZ = focusZ;
                spec.AimX = aimX;
                spec.AimY = occAimY;
                spec.AimZ = aimZ;

                if (!hasMemory)
                {
                    var (anchorX, anchorZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                    float toFocusX = focusX - spec.X;
                    float toFocusZ = focusZ - spec.Z;
                    float toFocusLen = MathF.Sqrt(toFocusX * toFocusX + toFocusZ * toFocusZ);
                    bool hasValidFocus = (focusX != 0f || focusZ != 0f) && toFocusLen > 12f && toFocusLen < 240f;
                    float centerX = hasValidFocus ? focusX : anchorX;
                    float centerZ = hasValidFocus ? focusZ : anchorZ;

                    float bestX = centerX;
                    float bestZ = centerZ;
                    float bestH = state.Terrain.SampleHeight(bestX, bestZ);
                    float maxBound = state.Terrain.MapHalfExtent - 18f;
                    for (int k = 0; k < 4; k++)
                    {
                        float ang = spec.Id * 0.7f + k * (MathF.PI * 0.5f);
                        float cx = Math.Clamp(centerX + MathF.Cos(ang) * 26f, -maxBound, maxBound);
                        float cz = Math.Clamp(centerZ + MathF.Sin(ang) * 26f, -maxBound, maxBound);
                        if (state.IsSolidBuildingAtXz(cx, cz, 3.5f))
                        {
                            continue;
                        }
                        float h = state.Terrain.SampleHeight(cx, cz);
                        if (h > bestH)
                        {
                            bestH = h;
                            bestX = cx;
                            bestZ = cz;
                        }
                    }

                    goalX = bestX;
                    goalZ = bestZ;
                    return;
                }

                float fdx = focusX - spec.X;
                float fdz = focusZ - spec.Z;
                float fLen = MathF.Sqrt(fdx * fdx + fdz * fdz);
                if (fLen < 1f)
                {
                    (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                    return;
                }

                float dirX = fdx / fLen;
                float dirZ = fdz / fLen;
                float perpX = -dirZ;
                float perpZ = dirX;
                float sideSign = (spec.Id & 1) == 0 ? 1f : -1f;

                // Evaluate flanking steps (left flank, right flank, crest-climb toward last-known position)
                float step = MathF.Min(42f, fLen * 0.65f);
                float cand1X = spec.X + (dirX * 0.65f + perpX * 0.76f * sideSign) * step;
                float cand1Z = spec.Z + (dirZ * 0.65f + perpZ * 0.76f * sideSign) * step;
                float cand2X = spec.X + (dirX * 0.65f - perpX * 0.76f * sideSign) * step;
                float cand2Z = spec.Z + (dirZ * 0.65f - perpZ * 0.76f * sideSign) * step;

                float h1 = state.Terrain.SampleHeight(cand1X, cand1Z);
                float h2 = state.Terrain.SampleHeight(cand2X, cand2Z);

                // Prefer the flanking shoulder that gets higher ground (sightline over ridge) unless it is a steep cliff
                if (h1 >= h2)
                {
                    goalX = cand1X;
                    goalZ = cand1Z;
                }
                else
                {
                    goalX = cand2X;
                    goalZ = cand2Z;
                }
                return;
            }

            float dx = target.X - spec.X;
            float dz = target.Z - spec.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);

            if (dist > spec.PreferredRange)
            {
                goalX = target.X;
                goalZ = target.Z;
            }
            else
            {
                float angle = MathF.Atan2(spec.Z - target.Z, spec.X - target.X) + (spec.Tier == SpectatorTier.Exemplar ? 0.9f : 0.4f);
                goalX = target.X + MathF.Cos(angle) * (spec.PreferredRange * 0.85f);
                goalZ = target.Z + MathF.Sin(angle) * (spec.PreferredRange * 0.85f);
            }

            float specSpeed = MathF.Sqrt(spec.VelX * spec.VelX + spec.VelZ * spec.VelZ);
            float desiredYaw = dist > 1e-3f ? MathF.Atan2(dx, dz) : spec.Yaw;
            float yawErr = NormalizeAngle(desiredYaw - spec.Yaw);
            float yawRate = Math.Clamp(yawErr * 3f, -5f, 5f);

            AimTrackerHelper.StepTrackedAim(
                ref spec.AimTracker,
                spec.Grid,
                new Vector3(spec.X, specEyeY, spec.Z),
                spec.Yaw,
                specSpeed,
                yawRate,
                target,
                dt,
                out aimX,
                out float aimY,
                out aimZ,
                out shouldFire,
                maxFireRange: 255f);

            spec.AimX = aimX;
            spec.AimY = aimY;
            spec.AimZ = aimZ;
            spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;

            // Tourists self-throttle when their Imperial weapons run hot
            if (shouldFire && spec.Tier == SpectatorTier.Tourist)
            {
                for (int i = 0; i < spec.Grid.Mounted.Count; i++)
                {
                    var m = spec.Grid.Mounted[i];
                    if (m.Spec.Kind == HardpointKind.Weapon &&
                        m.CurrentTemp > m.Spec.OptimalTemp + m.Spec.PlateauWidth * 0.45f)
                    {
                        shouldFire = false;
                        break;
                    }
                }
            }

            spec.FireCmd = shouldFire;
        }

        public static void AdvanceTracers(MatchState state, float dt)
        {
            for (int i = state.Tracers.Count - 1; i >= 0; i--)
            {
                var t = state.Tracers[i];
                float nextTtl = t.Ttl - dt;
                if (nextTtl <= 0f)
                {
                    state.Tracers.RemoveAt(i);
                }
                else
                {
                    state.Tracers[i] = t with { Ttl = nextTtl };
                }
            }
        }

        public static void AdvanceHitEvents(MatchState state, float dt)
        {
            for (int i = state.HitEvents.Count - 1; i >= 0; i--)
            {
                var h = state.HitEvents[i];
                float nextTtl = h.Ttl - dt;
                if (nextTtl <= 0f)
                {
                    state.HitEvents.RemoveAt(i);
                }
                else
                {
                    state.HitEvents[i] = h with { Ttl = nextTtl };
                }
            }
        }

        public static void UpdateMatchOutcome(MatchState state)
        {
            if (state.Phase != MatchPhase.Active)
            {
                return;
            }

            state.OrbitalDrop.CheckFinalRingCutoff();

            bool canRespawn = state.OrbitalDrop.CanAnyWaitingContenderRespawn();
            if (state.SquadSize > 1)
            {
                uint aliveSquadMask = 0;
                ContenderState? lowestActive = null;
                ContenderState? lowestWaiting = null;
                for (int i = 0; i < state.Contenders.Count; i++)
                {
                    var c = state.Contenders[i];
                    if (c.Alive)
                    {
                        if (c.SquadId < 32)
                        {
                            aliveSquadMask |= 1u << c.SquadId;
                        }
                        if (lowestActive is null || c.Id < lowestActive.Id)
                        {
                            lowestActive = c;
                        }
                    }
                    else if (c.WaitingForRespawn && canRespawn)
                    {
                        if (c.SquadId < 32)
                        {
                            aliveSquadMask |= 1u << c.SquadId;
                        }
                        if (lowestWaiting is null || c.Id < lowestWaiting.Id)
                        {
                            lowestWaiting = c;
                        }
                    }
                }

                int survivingSquads = BitOperations.PopCount(aliveSquadMask);
                if (survivingSquads <= 1)
                {
                    var winner = lowestActive ?? lowestWaiting;
                    state.Phase = MatchPhase.Completed;
                    state.WinnerContenderId = winner?.Id;
                    if (winner is not null)
                    {
                        state.Broadcast.EmitVictory(state.Time, winner.Id, state.MapKind);
                    }
                }
                return;
            }

            int aliveCount = 0;
            int waitingCount = 0;
            ContenderState? survivor = null;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.Alive)
                {
                    aliveCount++;
                    survivor = c;
                }
                else if (c.WaitingForRespawn && canRespawn)
                {
                    waitingCount++;
                }
            }

            if (aliveCount + waitingCount <= 1)
            {
                state.Phase = MatchPhase.Completed;
                state.WinnerContenderId = survivor?.Id;
                if (survivor is not null)
                {
                    state.Broadcast.EmitVictory(state.Time, survivor.Id, state.MapKind);
                }
            }
        }

        private static void AutoEquipAiCargo(MatchState state, ContenderState ai)
        {
            if (ai.Grid.Cargo.Count == 0)
            {
                return;
            }

            for (int c = ai.Grid.Cargo.Count - 1; c >= 0; c--)
            {
                var item = ai.Grid.Cargo[c];
                for (int h = 0; h < ai.Grid.Spec.Hardpoints.Length; h++)
                {
                    var hp = ai.Grid.Spec.Hardpoints[h];
                    if (!ChassisGrid.CanFit(hp, item))
                    {
                        continue;
                    }

                    var mounted = ai.Grid.GetMountedOn(hp.Id);
                    if (mounted is null || IsBetterModule(item, mounted.Spec))
                    {
                        state.TryEquipCargo(ai.Id, c, hp.Id);
                        break;
                    }
                }
            }
        }

        public static float GetModulePowerScore(ModuleSpec mod) =>
            mod.EffectivePowerScore > 0f
                ? mod.EffectivePowerScore
                : mod.WeaponDamage * MathF.Max(1, mod.BurstCount);

        private static bool IsBetterModule(ModuleSpec candidate, ModuleSpec current)
        {
            if (candidate.Kind == HardpointKind.Weapon && current.Kind == HardpointKind.Weapon)
            {
                return GetModulePowerScore(candidate) > GetModulePowerScore(current);
            }

            if (candidate.IsImperial && !current.IsImperial)
            {
                return true;
            }

            return candidate.Kind switch
            {
                HardpointKind.Engine => candidate.ThrustBonus > current.ThrustBonus,
                HardpointKind.Radiator => candidate.CoolingPower > current.CoolingPower,
                HardpointKind.Armor => candidate.ArmorBonus > current.ArmorBonus,
                _ => false
            };
        }
    }
}
