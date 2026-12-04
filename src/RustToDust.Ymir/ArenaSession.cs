using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public sealed class ArenaSession : IDisposable
    {
        public const float FixedDt = 1f / 60f;
        public const int SubStepCount = 4;
        public const int WorldBodyCapacity = 256;

        private const ulong GroundStableId = 1;
        private const ulong StaticBoxStableIdBase = 10;
        private const ulong ContenderStableIdBase = 1000;
        private const ulong SpectatorStableIdBase = 3000;

        private readonly Box3DSoaWorld _world;
        private readonly Dictionary<int, Box3DSoaBodyHandle> _contenderBodies = new();
        private readonly Dictionary<int, Box3DSoaBodyHandle> _spectatorBodies = new();
        private readonly Dictionary<ulong, (bool IsContender, int Index)> _entityByStableId = new();
        private bool _disposed;

        public ArenaSession(int seed = 42)
        {
            State = new MatchState(seed);
            State.ChassisSwapped += OnContenderChassisSwapped;

            _world = new Box3DSoaWorld(
                capacity: WorldBodyCapacity,
                gravityX: 0f,
                gravityY: -20f,
                gravityZ: 0f);

            BuildStaticArena();
            SpawnContenderBodies();
            SpawnSpectatorBodies();
        }

        public MatchState State { get; }
        public Box3DSoaWorld World => _world;

        public bool TryEquipCargo(int cargoIndex, string hardpointId) =>
            State.TryEquipCargo(cargoIndex, hardpointId);

        public bool TrySwapNearbyChassis() =>
            State.TrySwapNearbyChassis(0);

        public Box3DSoaBodyHandle? GetContenderBody(int contenderId) =>
            _contenderBodies.TryGetValue(contenderId, out var h) ? h : null;

        public Box3DSoaBodyHandle? GetSpectatorBody(int spectatorId) =>
            _spectatorBodies.TryGetValue(spectatorId, out var h) ? h : null;

        public void Step(PlayerInput input)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            State.Time += FixedDt;
            MatchRules.AdvanceTracers(State, FixedDt);
            State.Spectators.UpdateSafeRadius(State.Time);
            State.Spectators.AdvancePerimeterOrbits(FixedDt);

            UpdateRingClearance();
            MatchRules.ApplyPlayerInput(State, input);
            MatchRules.UpdateAiContenders(State, FixedDt);

            ApplyPhysicsDrives();
            _world.Step(FixedDt, SubStepCount);
            SyncBodiesFromWorld();

            StepThermalAndCooldowns();
            ProcessWeapons();
            MatchRules.UpdateMatchOutcome(State);
        }

        private void BuildStaticArena()
        {
            // Large 420m x 420m ground slab with top surface at y = 0
            _world.AddStaticBox(
                GroundStableId,
                (0f, -1f, 0f),
                (210f, 1f, 210f),
                friction: 0.25f,
                restitution: 0.05f);

            ulong nextId = StaticBoxStableIdBase;
            for (int i = 0; i < State.ArenaBoundaryBoxes.Count; i++)
            {
                var b = State.ArenaBoundaryBoxes[i];
                _world.AddStaticBox(
                    nextId++,
                    (b.X, b.Y, b.Z),
                    (b.HalfX, b.HalfY, b.HalfZ),
                    friction: 0.35f,
                    restitution: 0.1f);
            }

            for (int i = 0; i < State.ArenaCoverBoxes.Count; i++)
            {
                var b = State.ArenaCoverBoxes[i];
                _world.AddStaticBox(
                    nextId++,
                    (b.X, b.Y, b.Z),
                    (b.HalfX, b.HalfY, b.HalfZ),
                    friction: 0.4f,
                    restitution: 0.05f);
            }
        }

        private void SpawnContenderBodies()
        {
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                SpawnContenderBody(c);
            }
        }

        private void SpawnContenderBody(ContenderState c)
        {
            var spec = c.Grid.Spec;
            float volume = 8f * spec.HalfWidth * spec.HalfHeight * spec.HalfLength;
            float density = spec.MassKg / MathF.Max(0.1f, volume);
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, c.Yaw);
            ulong stableId = ContenderStableIdBase + (ulong)c.Id;

            var handle = _world.AddBox(
                stableId,
                (c.X, spec.HalfHeight + 0.1f, c.Z),
                (spec.HalfWidth, spec.HalfHeight, spec.HalfLength),
                density,
                (q.X, q.Y, q.Z, q.W),
                friction: 0.2f,
                restitution: 0.1f);

            _contenderBodies[c.Id] = handle;
            _entityByStableId[stableId] = (true, c.Id);
        }

        private void OnContenderChassisSwapped(ContenderState c)
        {
            if (_contenderBodies.TryGetValue(c.Id, out var oldHandle))
            {
                _world.RemoveBody(oldHandle);
                _contenderBodies.Remove(c.Id);
            }
            if (c.Alive)
            {
                SpawnContenderBody(c);
            }
        }

        private void SpawnSpectatorBodies()
        {
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                var spec = s.Grid.Spec;
                float volume = 8f * spec.HalfWidth * spec.HalfHeight * spec.HalfLength;
                float density = spec.MassKg / MathF.Max(0.1f, volume);
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, s.Yaw);
                ulong stableId = SpectatorStableIdBase + (ulong)s.Id;

                var handle = _world.AddBox(
                    stableId,
                    (s.X, spec.HalfHeight + 0.1f, s.Z),
                    (spec.HalfWidth, spec.HalfHeight, spec.HalfLength),
                    density,
                    (q.X, q.Y, q.Z, q.W),
                    friction: 0.2f,
                    restitution: 0.1f);

                _spectatorBodies[s.Id] = handle;
                _entityByStableId[stableId] = (false, i);
            }
        }

        private void UpdateRingClearance()
        {
            Span<RingContact> contacts = stackalloc RingContact[State.Contenders.Count];
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                contacts[i] = new RingContact(c.Id, c.X, c.Z, c.Alive);
            }
            State.Spectators.UpdateClearance(contacts);

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (s.Alive && s.Stance != SpectatorStance.Neutral && !s.BroadcastWakeupEmitted && s.TargetContenderId.HasValue)
                {
                    s.BroadcastWakeupEmitted = true;
                    if (s.Stance == SpectatorStance.Provoked)
                    {
                        if (s.Tier == SpectatorTier.Tourist)
                        {
                            State.Broadcast.EmitTouristPull(State.Time, s.TargetContenderId.Value);
                        }
                        else if (s.Tier == SpectatorTier.Exemplar)
                        {
                            State.Broadcast.EmitExemplarWakeup(State.Time, s.TargetContenderId.Value);
                        }
                    }
                    else if (s.Tier == SpectatorTier.Patron)
                    {
                        State.Broadcast.EmitPatronClearance(State.Time, s.TargetContenderId.Value);
                    }
                }
                else if (s.Stance == SpectatorStance.Neutral)
                {
                    s.BroadcastWakeupEmitted = false;
                }
            }
        }

        private void ApplyPhysicsDrives()
        {
            var view = _world.View;

            // Contenders
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.Alive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                float mass = view.Mass[lane];
                if (mass <= 0f)
                {
                    continue;
                }

                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var vel = new Vector3(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
                var angVel = new Vector3(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);

                var forward = Vector3.Transform(Vector3.UnitZ, q);
                forward.Y = 0f;
                if (forward.LengthSquared() < 1e-4f) forward = Vector3.UnitZ;
                else forward = Vector3.Normalize(forward);

                var right = Vector3.Cross(forward, Vector3.UnitY);
                var up = Vector3.Transform(Vector3.UnitY, q);

                float thrust = c.Grid.ComputeDriveThrust();
                float maxSpeed = MathF.Max(4f, c.Grid.Spec.MaxSpeed);
                float forwardSpeed = Vector3.Dot(vel, forward);
                float lateralSpeed = Vector3.Dot(vel, right);

                Vector3 force = Vector3.Zero;
                // Drive thrust with smooth terminal velocity drag at MaxSpeed
                force += forward * (c.ThrottleCmd * thrust - (thrust / maxSpeed) * forwardSpeed);
                // Lateral tire / stride grip
                force -= right * (lateralSpeed * mass * 8.5f);

                if (c.BrakeCmd)
                {
                    var horizVel = new Vector3(vel.X, 0f, vel.Z);
                    force -= horizVel * (mass * 7f);
                }

                // Engine heat from throttle
                if (MathF.Abs(c.ThrottleCmd) > 0.05f)
                {
                    for (int m = 0; m < c.Grid.Mounted.Count; m++)
                    {
                        var mod = c.Grid.Mounted[m];
                        if (mod.Spec.Kind == HardpointKind.Engine && mod.Spec.HeatOutput > 0f)
                        {
                            c.Grid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput * MathF.Abs(c.ThrottleCmd) * FixedDt);
                        }
                    }
                }

                float turnRate = c.Grid.ComputeTurnRate();
                // Steer > 0 turns right (clockwise looking from +Y down => negative Y torque when +Z is forward)
                float targetYawVel = -c.SteerCmd * turnRate;
                float hx = view.Size0[lane];
                float hz = view.Size2[lane];
                float iy = mass * (hx * hx + hz * hz) / 3f;

                Vector3 tiltAxis = Vector3.Cross(up, Vector3.UnitY);
                Vector3 torque = tiltAxis * (mass * 28f) - new Vector3(angVel.X, 0f, angVel.Z) * (mass * 6f);
                torque.Y = iy * (targetYawVel - angVel.Y) * 8f;

                view.ForceX[lane] = force.X;
                view.ForceY[lane] = force.Y;
                view.ForceZ[lane] = force.Z;
                view.TorqueX[lane] = torque.X;
                view.TorqueY[lane] = torque.Y;
                view.TorqueZ[lane] = torque.Z;
            }

            // Spectators
            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                float mass = view.Mass[lane];
                if (mass <= 0f)
                {
                    continue;
                }

                MatchRules.ComputeSpectatorBehavior(s, State, out float goalX, out float goalZ, out float aimX, out float aimZ, out _);

                var pos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var vel = new Vector3(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
                var angVel = new Vector3(view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);
                var up = Vector3.Transform(Vector3.UnitY, q);

                Vector3 toGoal = new Vector3(goalX - pos.X, 0f, goalZ - pos.Z);
                float dist = toGoal.Length();
                Vector3 desiredVel = dist > 0.5f ? Vector3.Normalize(toGoal) * MathF.Min(s.MaxSpeed, dist * 1.5f) : Vector3.Zero;
                Vector3 horizVel = new Vector3(vel.X, 0f, vel.Z);
                Vector3 force = (desiredVel - horizVel) * (mass * 4.5f);

                float desiredYaw = s.Stance == SpectatorStance.Neutral
                    ? MathF.Atan2(-pos.X, -pos.Z)
                    : MathF.Atan2(aimX - pos.X, aimZ - pos.Z);
                var forward = Vector3.Transform(Vector3.UnitZ, q);
                float currentYaw = MathF.Atan2(forward.X, forward.Z);
                float yawErr = MatchRules.NormalizeAngle(desiredYaw - currentYaw);

                float hx = view.Size0[lane];
                float hz = view.Size2[lane];
                float iy = mass * (hx * hx + hz * hz) / 3f;

                Vector3 tiltAxis = Vector3.Cross(up, Vector3.UnitY);
                Vector3 torque = tiltAxis * (mass * 26f) - new Vector3(angVel.X, 0f, angVel.Z) * (mass * 6f);
                torque.Y = iy * (Math.Clamp(yawErr * 3f, -5f, 5f) - angVel.Y) * 8f;

                view.ForceX[lane] = force.X;
                view.ForceY[lane] = force.Y;
                view.ForceZ[lane] = force.Z;
                view.TorqueX[lane] = torque.X;
                view.TorqueY[lane] = torque.Y;
                view.TorqueZ[lane] = torque.Z;
            }
        }

        private void SyncBodiesFromWorld()
        {
            var view = _world.View;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.Alive || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                c.X = view.PositionX[lane];
                c.Y = view.PositionY[lane];
                c.Z = view.PositionZ[lane];
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var forward = Vector3.Transform(Vector3.UnitZ, q);
                c.Yaw = MathF.Atan2(forward.X, forward.Z);
                float vx = view.VelocityX[lane];
                float vz = view.VelocityZ[lane];
                c.Speed = MathF.Sqrt(vx * vx + vz * vz);
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || !_spectatorBodies.TryGetValue(s.Id, out var handle))
                {
                    continue;
                }

                int lane = handle.Lane;
                s.X = view.PositionX[lane];
                s.Y = view.PositionY[lane];
                s.Z = view.PositionZ[lane];
                var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                var forward = Vector3.Transform(Vector3.UnitZ, q);
                s.Yaw = MathF.Atan2(forward.X, forward.Z);
            }
        }

        private void StepThermalAndCooldowns()
        {
            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.Alive)
                {
                    continue;
                }

                c.Grid.StepHeat(FixedDt);
                bool anyOverheat = false;
                for (int m = 0; m < c.Grid.Mounted.Count; m++)
                {
                    var mod = c.Grid.Mounted[m];
                    if (mod.Cooldown > 0f)
                    {
                        mod.Cooldown = MathF.Max(0f, mod.Cooldown - FixedDt);
                    }
                    if (mod.CurrentTemp > mod.Spec.OptimalTemp + mod.Spec.PlateauWidth * 0.6f)
                    {
                        anyOverheat = true;
                    }
                }

                if (anyOverheat && !c.OverheatWarned)
                {
                    c.OverheatWarned = true;
                    State.Broadcast.EmitOverheat(State.Time, c.Id);
                }
                else if (!anyOverheat)
                {
                    c.OverheatWarned = false;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive)
                {
                    continue;
                }

                s.Grid.StepHeat(FixedDt);
                for (int m = 0; m < s.Grid.Mounted.Count; m++)
                {
                    if (s.Grid.Mounted[m].Cooldown > 0f)
                    {
                        s.Grid.Mounted[m].Cooldown = MathF.Max(0f, s.Grid.Mounted[m].Cooldown - FixedDt);
                    }
                }
            }
        }

        private void ProcessWeapons()
        {
            var view = _world.View;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.Alive || !c.FireCmd || !_contenderBodies.TryGetValue(c.Id, out var handle))
                {
                    continue;
                }

                ulong shooterStableId = ContenderStableIdBase + (ulong)c.Id;
                FireMountedWeapons(
                    shooterStableId,
                    shooterContender: c,
                    shooterLabel: c.Name,
                    isSpectatorShooter: false,
                    shooterGrid: c.Grid,
                    shooterPos: new Vector3(c.X, c.Y, c.Z),
                    aimX: c.AimX,
                    aimZ: c.AimZ,
                    extraSpread: 0f,
                    view: view);
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral || !_spectatorBodies.TryGetValue(s.Id, out _))
                {
                    continue;
                }

                MatchRules.ComputeSpectatorBehavior(s, State, out _, out _, out float aimX, out float aimZ, out bool shouldFire);
                if (!shouldFire)
                {
                    continue;
                }

                ulong shooterStableId = SpectatorStableIdBase + (ulong)s.Id;
                FireMountedWeapons(
                    shooterStableId,
                    shooterContender: null,
                    shooterLabel: $"{s.Tier} Spectator",
                    isSpectatorShooter: true,
                    shooterGrid: s.Grid,
                    shooterPos: new Vector3(s.X, s.Y, s.Z),
                    aimX: aimX,
                    aimZ: aimZ,
                    extraSpread: s.AimSpreadRad,
                    view: view);
            }
        }

        private void FireMountedWeapons(
            ulong shooterStableId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            ChassisGrid shooterGrid,
            Vector3 shooterPos,
            float aimX,
            float aimZ,
            float extraSpread,
            Box3DSoaView view)
        {
            float targetY = ResolveAimTargetY(aimX, aimZ, shooterStableId);

            for (int m = 0; m < shooterGrid.Mounted.Count; m++)
            {
                var mod = shooterGrid.Mounted[m];
                if (mod.Spec.Kind != HardpointKind.Weapon || mod.Cooldown > 0f || mod.CurrentPerformance <= 0.05f)
                {
                    continue;
                }

                Vector3 horizDir = new Vector3(aimX - shooterPos.X, 0f, aimZ - shooterPos.Z);
                if (horizDir.LengthSquared() < 1e-3f)
                {
                    horizDir = Vector3.UnitZ;
                }
                else
                {
                    horizDir = Vector3.Normalize(horizDir);
                }

                float clearance = MathF.Max(shooterGrid.Spec.HalfWidth, shooterGrid.Spec.HalfLength) + 0.55f;
                Vector3 muzzle = new Vector3(
                    shooterPos.X + horizDir.X * clearance,
                    shooterPos.Y + shooterGrid.Spec.HalfHeight * 0.25f,
                    shooterPos.Z + horizDir.Z * clearance);

                Vector3 baseAim = new Vector3(aimX - muzzle.X, targetY - muzzle.Y, aimZ - muzzle.Z);
                if (baseAim.LengthSquared() < 1e-4f)
                {
                    baseAim = horizDir;
                }
                else
                {
                    baseAim = Vector3.Normalize(baseAim);
                }

                int burst = Math.Max(1, mod.Spec.BurstCount);
                float totalSpread = mod.Spec.SpreadRad + extraSpread;
                float range = MathF.Max(5f, mod.Spec.WeaponRange);
                uint tracerColor = mod.Spec.IsImperial ? 0xFFD966FFu : 0xFF8833FFu;

                for (int b = 0; b < burst; b++)
                {
                    float yawJitter = ((float)State.Rng.NextDouble() * 2f - 1f) * totalSpread;
                    float pitchJitter = ((float)State.Rng.NextDouble() * 2f - 1f) * (totalSpread * 0.35f);
                    var dir = ApplyAimSpread(baseAim, yawJitter, pitchJitter);

                    var hit = _world.CastRayClosest(
                        (muzzle.X, muzzle.Y, muzzle.Z),
                        (dir.X * range, dir.Y * range, dir.Z * range));

                    Vector3 endPt = hit.Hit
                        ? new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z)
                        : muzzle + dir * range;

                    State.Tracers.Add(new TracerEvent(
                        muzzle.X, muzzle.Y, muzzle.Z,
                        endPt.X, endPt.Y, endPt.Z,
                        tracerColor,
                        0.09f));

                    if (hit.Hit && hit.StableId != shooterStableId && _entityByStableId.TryGetValue(hit.StableId, out var targetRef))
                    {
                        ApplyHitToTarget(
                            targetRef,
                            hit.Point,
                            mod.Spec.WeaponDamage * mod.CurrentPerformance,
                            mod.Spec.HeatOutput * 0.25f,
                            shooterContender,
                            shooterLabel,
                            isSpectatorShooter,
                            view);
                    }
                }

                shooterGrid.InjectHardpointHeat(mod.HardpointId, mod.Spec.HeatOutput);
                mod.Cooldown = mod.Spec.FireCooldown;

                if (shooterContender is not null)
                {
                    State.LastGunfireX = shooterPos.X;
                    State.LastGunfireZ = shooterPos.Z;
                    State.LastGunfireTime = State.Time;
                }
            }
        }

        private void ApplyHitToTarget(
            (bool IsContender, int Index) targetRef,
            (float X, float Y, float Z) hitPoint,
            float damage,
            float heatTransfer,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            Box3DSoaView view)
        {
            if (targetRef.IsContender)
            {
                var target = State.Contenders[targetRef.Index];
                if (!target.Alive || !_contenderBodies.TryGetValue(target.Id, out var body))
                {
                    return;
                }

                var (localRight, localForward, localHeightNorm) = ComputeLocalHitCoords(hitPoint, body.Lane, target.Grid.Spec, view);
                var result = target.Grid.ApplyHit(localRight, localForward, localHeightNorm, damage, heatTransfer);
                if (result.CoreDestroyed)
                {
                    HandleContenderEliminated(target, shooterContender, shooterLabel, isSpectatorShooter);
                }
            }
            else
            {
                var spec = State.Spectators.Spectators[targetRef.Index];
                if (!spec.Alive || !_spectatorBodies.TryGetValue(spec.Id, out var body))
                {
                    return;
                }

                if (shooterContender is not null)
                {
                    bool newlyProvoked = State.Spectators.OnSpectatorDamaged(spec, shooterContender.Id);
                    if (newlyProvoked)
                    {
                        spec.BroadcastWakeupEmitted = true;
                        if (spec.Tier == SpectatorTier.Tourist)
                        {
                            State.Broadcast.EmitTouristPull(State.Time, shooterContender.Id);
                        }
                        else if (spec.Tier == SpectatorTier.Exemplar)
                        {
                            State.Broadcast.EmitExemplarWakeup(State.Time, shooterContender.Id);
                        }
                    }
                }

                var (localRight, localForward, localHeightNorm) = ComputeLocalHitCoords(hitPoint, body.Lane, spec.Grid.Spec, view);
                var result = spec.Grid.ApplyHit(localRight, localForward, localHeightNorm, damage, heatTransfer);
                if (result.CoreDestroyed)
                {
                    HandleSpectatorDestroyed(spec, shooterContender, shooterLabel);
                }
            }
        }

        private void HandleContenderEliminated(
            ContenderState victim,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter)
        {
            if (_contenderBodies.TryGetValue(victim.Id, out var handle))
            {
                _world.RemoveBody(handle);
                _contenderBodies.Remove(victim.Id);
            }

            if (shooterContender is not null)
            {
                shooterContender.Kills++;
            }

            State.SpawnChassisDrop(victim.X, victim.Z, victim.Grid.Spec);
            for (int i = 0; i < victim.Grid.Mounted.Count; i++)
            {
                State.SpawnModuleDrop(victim.X + (i - 1) * 0.9f, victim.Z + 1.2f, victim.Grid.Mounted[i].Spec);
            }

            State.Broadcast.EmitElimination(State.Time, shooterLabel, victim.Name, isSpectatorShooter);
        }

        private void HandleSpectatorDestroyed(SpectatorState spec, ContenderState? shooterContender, string shooterLabel)
        {
            if (_spectatorBodies.TryGetValue(spec.Id, out var handle))
            {
                _world.RemoveBody(handle);
                _spectatorBodies.Remove(spec.Id);
            }

            if (shooterContender is not null)
            {
                shooterContender.Kills++;
            }

            var drops = SpectatorRing.RollSalvageDrops(spec, State.Rng);
            for (int i = 0; i < drops.Count; i++)
            {
                State.SpawnModuleDrop(spec.X + (i - 0.5f) * 1.1f, spec.Z, drops[i]);
            }

            State.Broadcast.EmitElimination(State.Time, shooterLabel, $"{spec.Tier} Spectator", false);
        }

        private static (float LocalRight, float LocalForward, float LocalHeightNorm) ComputeLocalHitCoords(
            (float X, float Y, float Z) hitPoint,
            int lane,
            ChassisSpec spec,
            Box3DSoaView view)
        {
            var bodyPos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            var bodyQuat = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var local = Vector3.Transform(new Vector3(hitPoint.X, hitPoint.Y, hitPoint.Z) - bodyPos, Quaternion.Conjugate(bodyQuat));

            float localRight = Math.Clamp(-local.X / MathF.Max(0.1f, spec.HalfWidth), -1f, 1f);
            float localForward = Math.Clamp(local.Z / MathF.Max(0.1f, spec.HalfLength), -1f, 1f);
            float localHeightNorm = Math.Clamp((local.Y / MathF.Max(0.1f, spec.HalfHeight)) * 0.5f + 0.5f, 0f, 1f);
            return (localRight, localForward, localHeightNorm);
        }

        private float ResolveAimTargetY(float aimX, float aimZ, ulong shooterStableId)
        {
            float bestDistSq = 9f * 9f;
            float bestY = 0.9f;

            for (int i = 0; i < State.Contenders.Count; i++)
            {
                var c = State.Contenders[i];
                if (!c.Alive || ContenderStableIdBase + (ulong)c.Id == shooterStableId)
                {
                    continue;
                }
                float dx = c.X - aimX;
                float dz = c.Z - aimZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestY = c.Y;
                }
            }

            for (int i = 0; i < State.Spectators.Spectators.Count; i++)
            {
                var s = State.Spectators.Spectators[i];
                if (!s.Alive || SpectatorStableIdBase + (ulong)s.Id == shooterStableId)
                {
                    continue;
                }
                float dx = s.X - aimX;
                float dz = s.Z - aimZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestY = s.Y;
                }
            }

            return bestY;
        }

        private static Vector3 ApplyAimSpread(Vector3 baseDir, float yawOffset, float pitchOffset)
        {
            var yawQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawOffset);
            var rotated = Vector3.Transform(baseDir, yawQ);
            var right = Vector3.Cross(rotated, Vector3.UnitY);
            if (right.LengthSquared() > 1e-4f)
            {
                var pitchQ = Quaternion.CreateFromAxisAngle(Vector3.Normalize(right), pitchOffset);
                rotated = Vector3.Transform(rotated, pitchQ);
            }
            return Vector3.Normalize(rotated);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            State.ChassisSwapped -= OnContenderChassisSwapped;
            _world.Dispose();
        }
    }
}
