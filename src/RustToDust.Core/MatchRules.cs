using System;
using System.Numerics;

namespace RustToDust.Core
{
    public delegate bool LineOfSightCheck(float ax, float ay, float az, float bx, float by, float bz);

    public static class MatchRules
    {
        public const float VtolMinClearanceAgl = 2.5f;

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

        public static void ApplyPlayerInput(MatchState state, PlayerInput input)
        {
            var player = state.Player;
            if (!player.Alive)
            {
                player.ThrottleCmd = 0f;
                player.SteerCmd = 0f;
                player.VerticalThrottleCmd = 0f;
                player.FireCmd = false;
                player.BrakeCmd = true;
                return;
            }

            player.ThrottleCmd = Math.Clamp(input.Throttle, -1f, 1f);
            player.SteerCmd = Math.Clamp(input.Steer, -1f, 1f);
            player.VerticalThrottleCmd = Math.Clamp(input.VerticalThrottle, -1f, 1f);
            player.AimX = input.AimWorldX;
            player.AimY = input.AimWorldY;
            player.AimZ = input.AimWorldZ;
            player.FireCmd = input.Fire;
            player.BrakeCmd = input.Brake;

            if (input.InteractPickup)
            {
                state.TryInteractNearestDrop(0);
            }
        }

        public static void UpdateAiContenders(MatchState state, float dt, LineOfSightCheck? hasLos = null, int tickIndex = -1)
        {
            float safeLimit = MathF.Max(30f, state.Spectators.SafeRadius - 25f);

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var ai = state.Contenders[i];
                if (ai.IsPlayer || !ai.Alive)
                {
                    continue;
                }

                ai.AiScavengeCooldown = MathF.Max(0f, ai.AiScavengeCooldown - dt);
                AutoEquipAiCargo(state, ai);

                float distFromCenter = MathF.Sqrt(ai.X * ai.X + ai.Z * ai.Z);
                float goalX = 0f;
                float goalZ = 0f;
                bool hasGoal = false;
                bool wantFire = false;
                float aimX = ai.X + MathF.Sin(ai.Yaw) * 25f;
                float aimZ = ai.Z + MathF.Cos(ai.Yaw) * 25f;

                // 1. Stay inside the shrinking Safe Circle
                if (distFromCenter > safeLimit)
                {
                    goalX = 0f;
                    goalZ = 0f;
                    hasGoal = true;
                }

                // 2. Find nearest hostile contender with actual live line-of-sight (staggered on Sion when tickIndex >= 0)
                ContenderState? target = null;
                float bestEnemyDistSq = 215f * 215f;
                float aiEyeY = GetObserverEyeY(ai.Y, ai.Grid.Spec.HalfHeight);
                bool reusePriorTarget = state.MapKind == ArenaMapKind.Sion &&
                    tickIndex >= 0 &&
                    ((tickIndex + i) & 1) != 0 &&
                    ai.AiTargetContenderId.HasValue;
                if (reusePriorTarget)
                {
                    int tid = ai.AiTargetContenderId!.Value;
                    if (tid >= 0 && tid < state.Contenders.Count && state.Contenders[tid].Alive)
                    {
                        var prior = state.Contenders[tid];
                        float dx = prior.X - ai.X;
                        float dz = prior.Z - ai.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < bestEnemyDistSq &&
                            (hasLos is null || hasLos(ai.X, aiEyeY, ai.Z, prior.X, GetTargetAimY(prior.Y, prior.Grid.Spec.HalfHeight), prior.Z)))
                        {
                            bestEnemyDistSq = d2;
                            target = prior;
                        }
                    }
                }
                else
                {
                    for (int j = 0; j < state.Contenders.Count; j++)
                    {
                        var other = state.Contenders[j];
                        if (other.Id == ai.Id || !other.Alive)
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
                            !hasLos(ai.X, aiEyeY, ai.Z, other.X, GetTargetAimY(other.Y, other.Grid.Spec.HalfHeight), other.Z))
                        {
                            continue;
                        }

                        bestEnemyDistSq = d2;
                        target = other;
                    }
                    ai.AiTargetContenderId = target?.Id;
                }

                // 3. Scavenge nearby upgrades when safe
                if (!hasGoal && ai.AiScavengeCooldown <= 0f)
                {
                    GroundDrop? bestDrop = null;
                    float bestDropDistSq = 85f * 85f;
                    for (int d = 0; d < state.GroundDrops.Count; d++)
                    {
                        var drop = state.GroundDrops[d];
                        if (drop.PickedUp)
                        {
                            continue;
                        }

                        if (drop.Chassis is not null && drop.Chassis.MassKg <= ai.Grid.Spec.MassKg)
                        {
                            continue;
                        }

                        float dx = drop.X - ai.X;
                        float dz = drop.Z - ai.Z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 < bestDropDistSq)
                        {
                            bestDropDistSq = d2;
                            bestDrop = drop;
                        }
                    }

                    if (bestDrop is not null)
                    {
                        goalX = bestDrop.X;
                        goalZ = bestDrop.Z;
                        hasGoal = true;

                        if (bestDropDistSq <= MatchState.PickupRadius * MatchState.PickupRadius)
                        {
                            if (bestDrop.Module is not null)
                            {
                                state.TryPickupNearbyModule(ai.Id);
                            }
                            else if (bestDrop.Chassis is not null)
                            {
                                state.TrySwapNearbyChassis(ai.Id);
                            }
                            ai.AiScavengeCooldown = 2.5f;
                        }
                    }
                }

                // 4. Combat or third-party gunfire investigation
                if (target is not null)
                {
                    aimX = target.X;
                    aimZ = target.Z;
                    float dist = MathF.Sqrt(bestEnemyDistSq);
                    wantFire = dist <= 165f;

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
                ai.AimX = aimX;
                ai.AimY = target is not null ? GetTargetAimY(target.Y, target.Grid.Spec.HalfHeight) : float.NaN;
                ai.AimZ = aimZ;
                ai.FireCmd = wantFire;
            }
        }

        public static void ComputeSpectatorBehavior(
            SpectatorState spec,
            MatchState state,
            out float goalX,
            out float goalZ,
            out float aimX,
            out float aimZ,
            out bool shouldFire)
        {
            if (spec.Stance == SpectatorStance.Neutral || !spec.TargetContenderId.HasValue)
            {
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap);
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
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap);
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
                aimX = focusX;
                aimZ = focusZ;

                if (!hasMemory)
                {
                    var (anchorX, anchorZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap);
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
                        if (state.SionMap is not null && state.SionMap.IsInsideAnyBuildingXz(cx, cz, 3.5f))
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
                    (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap);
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

            aimX = target.X;
            aimZ = target.Z;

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

            shouldFire = dist <= 255f;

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

            if (!state.Player.Alive)
            {
                state.Phase = MatchPhase.Defeat;
                return;
            }

            int aliveCount = 0;
            for (int i = 0; i < state.Contenders.Count; i++)
            {
                if (state.Contenders[i].Alive)
                {
                    aliveCount++;
                }
            }

            if (aliveCount <= 1 && state.Player.Alive)
            {
                state.Phase = MatchPhase.Victory;
                state.Broadcast.EmitVictory(state.Time, state.Player.Id);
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

        private static bool IsBetterModule(ModuleSpec candidate, ModuleSpec current)
        {
            if (candidate.IsImperial && !current.IsImperial)
            {
                return true;
            }

            return candidate.Kind switch
            {
                HardpointKind.Weapon => candidate.WeaponDamage * MathF.Max(1, candidate.BurstCount) >
                                        current.WeaponDamage * MathF.Max(1, current.BurstCount),
                HardpointKind.Engine => candidate.ThrustBonus > current.ThrustBonus,
                HardpointKind.Radiator => candidate.CoolingPower > current.CoolingPower,
                HardpointKind.Armor => candidate.ArmorBonus > current.ArmorBonus,
                _ => false
            };
        }
    }
}
