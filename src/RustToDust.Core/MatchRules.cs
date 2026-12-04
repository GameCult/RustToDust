using System;

namespace RustToDust.Core
{
    public static class MatchRules
    {
        public static float NormalizeAngle(float rad)
        {
            while (rad > MathF.PI) rad -= MathF.Tau;
            while (rad < -MathF.PI) rad += MathF.Tau;
            return rad;
        }

        public static void ApplyPlayerInput(MatchState state, PlayerInput input)
        {
            var player = state.Player;
            if (!player.Alive)
            {
                player.ThrottleCmd = 0f;
                player.SteerCmd = 0f;
                player.FireCmd = false;
                player.BrakeCmd = true;
                return;
            }

            player.ThrottleCmd = Math.Clamp(input.Throttle, -1f, 1f);
            player.SteerCmd = Math.Clamp(input.Steer, -1f, 1f);
            player.AimX = input.AimWorldX;
            player.AimZ = input.AimWorldZ;
            player.FireCmd = input.Fire;
            player.BrakeCmd = input.Brake;

            if (input.InteractPickup)
            {
                if (!state.TryPickupNearbyModule(0))
                {
                    state.TrySwapNearbyChassis(0);
                }
            }
        }

        public static void UpdateAiContenders(MatchState state, float dt)
        {
            float safeLimit = MathF.Max(15f, state.Spectators.SafeRadius - 10f);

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
                float aimX = ai.X + MathF.Sin(ai.Yaw) * 20f;
                float aimZ = ai.Z + MathF.Cos(ai.Yaw) * 20f;

                // 1. Stay inside the shrinking Safe Circle
                if (distFromCenter > safeLimit)
                {
                    goalX = 0f;
                    goalZ = 0f;
                    hasGoal = true;
                }

                // 2. Find nearest hostile contender
                ContenderState? target = null;
                float bestEnemyDistSq = 90f * 90f;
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
                    if (d2 < bestEnemyDistSq)
                    {
                        bestEnemyDistSq = d2;
                        target = other;
                    }
                }

                // 3. Scavenge nearby upgrades when safe
                if (!hasGoal && ai.AiScavengeCooldown <= 0f)
                {
                    GroundDrop? bestDrop = null;
                    float bestDropDistSq = 34f * 34f;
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
                    wantFire = dist <= 72f;

                    if (!hasGoal)
                    {
                        if (dist > 34f)
                        {
                            goalX = target.X;
                            goalZ = target.Z;
                        }
                        else
                        {
                            // Orbit target instead of ramming headlong
                            float tangentAngle = MathF.Atan2(ai.Z - target.Z, ai.X - target.X) + 0.7f;
                            goalX = target.X + MathF.Cos(tangentAngle) * 26f;
                            goalZ = target.Z + MathF.Sin(tangentAngle) * 26f;
                        }
                        hasGoal = true;
                    }
                }
                else if (!hasGoal && state.LastGunfireX.HasValue && state.LastGunfireZ.HasValue &&
                         state.Time - state.LastGunfireTime < 8f)
                {
                    goalX = state.LastGunfireX.Value;
                    goalZ = state.LastGunfireZ.Value;
                    hasGoal = true;
                }
                else if (!hasGoal)
                {
                    float patrolAngle = ai.Id * 0.9f + state.Time * 0.15f;
                    float r = MathF.Min(safeLimit * 0.65f, 45f);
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
                ai.AimX = aimX;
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
                (goalX, goalZ) = state.Spectators.GetPerimeterSlot(spec);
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
                (goalX, goalZ) = state.Spectators.GetPerimeterSlot(spec);
                aimX = 0f;
                aimZ = 0f;
                shouldFire = false;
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

            shouldFire = dist <= 115f;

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
