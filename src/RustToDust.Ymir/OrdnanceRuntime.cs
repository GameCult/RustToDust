using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public enum OrdnanceEventKind : byte
    {
        Spawned = 0,
        StageTransition = 1,
        Split = 2,
        Detonated = 3,
        Intercepted = 4,
        Expired = 5
    }

    public readonly record struct OrdnanceNetEvent(
        int OrdnanceId,
        int ParentOrdnanceId,
        OrdnanceEventKind Kind,
        ulong ShooterStableId,
        bool IsSpectatorShooter,
        int ShooterEntityId,
        ProceduralWeaponKey? WeaponKey,
        byte NodeDefIndex,
        Vector3 Pos,
        Vector3 Vel,
        int TargetEntityId,
        bool TargetIsSpectator,
        float SimTime,
        byte VisualShape,
        uint ColorRgba);

    public readonly record struct OrdnanceFireRequest(
        MountedModule Module,
        ulong ShooterStableId,
        ContenderState? ShooterContender,
        string ShooterLabel,
        bool IsSpectatorShooter,
        int ShooterEntityId,
        Vector3 ShooterPos,
        Vector3 MuzzlePos,
        Vector3 AimDir,
        float AimDist,
        float SpreadRad,
        ulong TargetEntityStableId,
        OrdnanceNodeDef RootDef,
        ProceduralWeaponKey? WeaponKey);

    public interface IOrdnanceTargetSink
    {
        Box3DSoaWorld World { get; }
        MatchState State { get; }
        bool HasLineOfSight(float x0, float y0, float z0, float x1, float y1, float z1);
        bool TryResolveActor(ulong stableId, out bool isContender, out int index);
        Vector3 GetActorAimPosition(bool isContender, int index);
        void ApplyDirectHit(
            ulong targetStableId,
            (float X, float Y, float Z) hitPoint,
            Vector3 shotDir,
            Vector3 shooterPos,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isAirburst,
            float damage,
            float heatTransfer,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId);
        void ApplySplashDamage(
            Vector3 center,
            float radius,
            float splashDamage,
            float heatTransfer,
            WeaponVisualClass weaponClass,
            string weaponId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId,
            ulong ignoreStableId);
        void EmitTracer(
            Vector3 start,
            Vector3 end,
            uint colorRgba,
            float ttl,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isSpectatorShooter,
            int shooterEntityId);
        void EmitNonActorHit(
            HitTargetKind targetKind,
            int targetId,
            Vector3 hitPoint,
            Vector3 normal,
            Vector3 shooterPos,
            WeaponVisualClass weaponClass,
            string weaponId,
            bool isAirburst,
            bool isSpectatorShooter,
            int shooterEntityId);
        void StampTerrainImpact(float x, float z, float craterRadius, float craterDepth, float scorchRadius);
        void PrewarmBuildingRayTiles(Vector3 origin, Vector3 dir, float distance);
        bool TryRaycastNonResidentStatic(
            Vector3 origin,
            Vector3 dir,
            float maxDistance,
            out ulong stableId,
            out Vector3 point,
            out Vector3 normal,
            out float distance);
        void ApplyBuildingImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage);
        void PrewarmTreeRayTiles(Vector3 origin, Vector3 dir, float distance);
        void ApplyTreeImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage);
        void PrewarmFloodlightRayTiles(Vector3 origin, Vector3 dir, float distance);
        void ApplyFloodlightImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage);
        void ApplyCuratedPropImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage);
        bool TryHitAirborneTarget(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            ulong shooterStableId,
            out ulong targetStableId,
            out float hitDist,
            out Vector3 hitPoint,
            out Vector3 hitNormal);
        void ApplyAirborneTargetImpact(
            ulong targetStableId,
            Vector3 hitPoint,
            Vector3 shotDir,
            float damage,
            ContenderState? shooterContender,
            bool isSpectatorShooter,
            int shooterEntityId);
    }

    public struct LiveOrdnanceInstance
    {
        public bool Active;
        public int OrdnanceId;
        public int ParentOrdnanceId;
        public ulong ShooterStableId;
        public int ShooterContenderId;
        public bool IsSpectatorShooter;
        public string ShooterLabel;
        public string WeaponId;
        public ProceduralWeaponKey? WeaponKey;
        public OrdnanceNodeDef Def;
        public byte Depth;
        public Vector3 Pos;
        public Vector3 PrevPos;
        public Vector3 Vel;
        public Vector3 SurfaceNormal;
        public Vector3 AnchorPos;
        public Vector3 ShooterOriginPos;
        public ulong TargetStableId;
        public float Age;
        public float StageAge;
        public float WhileAliveTimer;
        public int WhileAliveCount;
        public float OrbitAngle;
        public float Hp;
        public bool Armed;
        public bool EjectSabotVfx;
        public byte PenetrationsUsed;
        public ulong LastPenetratedStableId;
        public float DamageScale;
        public int CreatedStep;
    }

    public sealed class OrdnanceRuntime
    {
        public const int PoolCapacity = 256;

        private readonly IOrdnanceTargetSink _sink;
        private readonly LiveOrdnanceInstance[] _pool = new LiveOrdnanceInstance[PoolCapacity];
        private readonly List<OrdnanceNetEvent> _netEvents = new(64);
        private ulong _activeMask0;
        private ulong _activeMask1;
        private ulong _activeMask2;
        private ulong _activeMask3;
        private int _nextOrdnanceId = 1;
        private int _stepCounter;

        public OrdnanceRuntime(IOrdnanceTargetSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        }

        public int ActiveCount { get; private set; }
        public int MaxObservedDepth { get; private set; }
        public ReadOnlySpan<LiveOrdnanceInstance> PoolSpan => _pool;

        public void GetActiveMasks(out ulong m0, out ulong m1, out ulong m2, out ulong m3)
        {
            m0 = _activeMask0;
            m1 = _activeMask1;
            m2 = _activeMask2;
            m3 = _activeMask3;
        }

        private void SetActiveBit(int slot)
        {
            ulong bit = 1UL << (slot & 63);
            switch (slot >> 6)
            {
                case 0: _activeMask0 |= bit; break;
                case 1: _activeMask1 |= bit; break;
                case 2: _activeMask2 |= bit; break;
                case 3: _activeMask3 |= bit; break;
            }
        }

        private void ClearActiveBit(int slot)
        {
            ulong bit = ~(1UL << (slot & 63));
            switch (slot >> 6)
            {
                case 0: _activeMask0 &= bit; break;
                case 1: _activeMask1 &= bit; break;
                case 2: _activeMask2 &= bit; break;
                case 3: _activeMask3 &= bit; break;
            }
        }

        public void Reset()
        {
            Array.Clear(_pool, 0, _pool.Length);
            _netEvents.Clear();
            _activeMask0 = 0UL;
            _activeMask1 = 0UL;
            _activeMask2 = 0UL;
            _activeMask3 = 0UL;
            ActiveCount = 0;
            MaxObservedDepth = 0;
            _nextOrdnanceId = 1;
            _stepCounter = 0;
        }

        public void DrainNetEvents(List<OrdnanceNetEvent> dest)
        {
            if (_netEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_netEvents);
            _netEvents.Clear();
        }

        public void FireWeapon(in OrdnanceFireRequest req)
        {
            var mod = req.Module;
            int burst = Math.Max(1, mod.Spec.BurstCount);
            float perfScale = Math.Clamp(mod.CurrentPerformance, 0.05f, 1.5f);
            float spread = MathF.Max(0f, req.SpreadRad);
            var rng = _sink.State.Rng;

            for (int b = 0; b < burst; b++)
            {
                float yawJitter = ((float)rng.NextDouble() * 2f - 1f) * spread;
                float pitchJitter = ((float)rng.NextDouble() * 2f - 1f) * (spread * 0.35f);
                Vector3 dir = ApplySpread(req.AimDir, yawJitter, pitchJitter);

                if (req.RootDef.Motion == OrdnanceMotion.HitscanBeam)
                {
                    ResolveHitscanBeam(
                        req.RootDef,
                        req.MuzzlePos,
                        dir,
                        req.AimDist,
                        req.ShooterPos,
                        req.ShooterStableId,
                        req.ShooterContender,
                        req.ShooterLabel,
                        req.IsSpectatorShooter,
                        req.ShooterEntityId,
                        mod.Spec.Id,
                        perfScale,
                        burstIndex: b);
                }
                else
                {
                    Vector3 launchDir = ApplyPitchBias(dir, req.RootDef.LaunchPitchBiasDeg);
                    Vector3 vel = launchDir * req.RootDef.InitialSpeed;
                    SpawnInstance(
                        parentId: 0,
                        depth: 0,
                        req.RootDef,
                        req.ShooterStableId,
                        req.ShooterContender?.Id ?? -1,
                        req.IsSpectatorShooter,
                        req.ShooterLabel,
                        mod.Spec.Id,
                        req.WeaponKey,
                        req.MuzzlePos,
                        vel,
                        Vector3.UnitY,
                        req.ShooterPos,
                        req.TargetEntityStableId,
                        perfScale,
                        OrdnanceEventKind.Spawned,
                        createdStep: _stepCounter - 1);
                }
            }
        }

        public void Step(float dt)
        {
            _stepCounter++;
            if (ActiveCount == 0)
            {
                return;
            }

            var state = _sink.State;
            ulong m0 = _activeMask0;
            ulong m1 = _activeMask1;
            ulong m2 = _activeMask2;
            ulong m3 = _activeMask3;

            StepMaskWord(m0, 0, dt, state);
            StepMaskWord(m1, 64, dt, state);
            StepMaskWord(m2, 128, dt, state);
            StepMaskWord(m3, 192, dt, state);
        }

        private void StepMaskWord(ulong word, int baseIdx, float dt, MatchState state)
        {
            while (word != 0UL)
            {
                int i = baseIdx + BitOperations.TrailingZeroCount(word);
                word &= word - 1UL;

                if (!_pool[i].Active || _pool[i].CreatedStep == _stepCounter)
                {
                    continue;
                }

                ref var inst = ref _pool[i];
                var def = inst.Def;

                inst.PrevPos = inst.Pos;
                inst.Age += dt;
                inst.StageAge += dt;

                if (!inst.Armed && inst.StageAge >= def.ArmDelay)
                {
                    inst.Armed = true;
                }

                if (def.WhileAlive is { } wa)
                {
                    StepWhileAlive(ref inst, wa, dt);
                    if (!inst.Active)
                    {
                        continue;
                    }
                }

                Vector3 prevVel = inst.Vel;
                Vector3 nextPos = AdvanceKinematics(ref inst, dt, state.Terrain);

                if (def.Motion is OrdnanceMotion.Ballistic or OrdnanceMotion.RocketBoosted or OrdnanceMotion.HomingMissile)
                {
                    if (SweepDynamicProjectile(i, nextPos, state.Terrain))
                    {
                        continue;
                    }
                }
                else
                {
                    inst.Pos = nextPos;
                }

                EvaluatePostStepTriggers(i, prevVel, state.Terrain);
            }
        }

        public bool TryFindBestHostileAirborneOrdnance(
            Vector3 muzzle,
            ulong shooterStableId,
            Quaternion shooterQuat,
            float minPitchDeg,
            float maxPitchDeg,
            float maxRange,
            out int ordnanceId,
            out Vector3 targetPos)
        {
            ordnanceId = 0;
            targetPos = Vector3.Zero;
            if (ActiveCount == 0)
            {
                return false;
            }

            float bestDistSq = maxRange * maxRange;
            bool found = false;
            bool shooterIsContender = _sink.TryResolveActor(shooterStableId, out bool sIsC, out int shooterContenderId) && sIsC;

            for (int wordIdx = 0; wordIdx < 4; wordIdx++)
            {
                ulong word = wordIdx switch
                {
                    0 => _activeMask0,
                    1 => _activeMask1,
                    2 => _activeMask2,
                    _ => _activeMask3
                };
                int baseIdx = wordIdx << 6;
                while (word != 0UL)
                {
                    int i = baseIdx + BitOperations.TrailingZeroCount(word);
                    word &= word - 1UL;

                    if (!_pool[i].Active)
                    {
                        continue;
                    }
                    ref readonly var inst = ref _pool[i];
                    if (inst.Def.InterceptHp <= 0f || IsFriendlyOrdnance(shooterStableId, shooterIsContender, shooterContenderId, in inst))
                    {
                        continue;
                    }
                    if (inst.Def.Motion is not (OrdnanceMotion.LoiterOrbit or OrdnanceMotion.HomingMissile or OrdnanceMotion.RocketBoosted))
                    {
                        continue;
                    }

                    Vector3 delta = inst.Pos - muzzle;
                    float d2 = delta.LengthSquared();
                    if (d2 > bestDistSq || d2 < 1e-3f)
                    {
                        continue;
                    }

                    float pitchDeg = MatchRules.ComputeLocalPitchDeg(delta, shooterQuat);
                    if (pitchDeg < minPitchDeg || pitchDeg > maxPitchDeg)
                    {
                        continue;
                    }

                    if (!_sink.HasLineOfSight(muzzle.X, muzzle.Y, muzzle.Z, inst.Pos.X, inst.Pos.Y, inst.Pos.Z))
                    {
                        continue;
                    }

                    bestDistSq = d2;
                    ordnanceId = inst.OrdnanceId;
                    targetPos = inst.Pos;
                    found = true;
                }
            }

            return found;
        }

        private void StepWhileAlive(ref LiveOrdnanceInstance inst, OrdnanceWhileAliveDef wa, float dt)
        {
            inst.WhileAliveTimer += dt;
            if (inst.WhileAliveTimer < wa.Interval || inst.WhileAliveCount >= wa.MaxPulses)
            {
                return;
            }

            inst.WhileAliveTimer -= wa.Interval;
            inst.WhileAliveCount++;

            if (wa.ChildNode is { Motion: OrdnanceMotion.HitscanBeam } childBeam)
            {
                if (TryAcquireDownwardTarget(in inst, wa, out ulong targetStableId, out Vector3 aimPos))
                {
                    Vector3 dir = Vector3.Normalize(aimPos - inst.Pos);
                    ContenderState? shooterContender = !inst.IsSpectatorShooter &&
                                                       inst.ShooterContenderId >= 0 &&
                                                       inst.ShooterContenderId < _sink.State.Contenders.Count
                        ? _sink.State.Contenders[inst.ShooterContenderId]
                        : null;

                    ResolveHitscanBeam(
                        childBeam,
                        inst.Pos,
                        dir,
                        aimDist: MathF.Max(childBeam.Range, Vector3.Distance(inst.Pos, aimPos) + 5f),
                        inst.Pos,
                        inst.ShooterStableId,
                        shooterContender,
                        inst.ShooterLabel,
                        inst.IsSpectatorShooter,
                        inst.IsSpectatorShooter
                            ? (int)(inst.ShooterStableId - 3000UL)
                            : inst.ShooterContenderId,
                        inst.WeaponId,
                        inst.DamageScale,
                        burstIndex: 0);
                }
            }

            if ((wa.RadialDamage > 0f || wa.RadialHeat > 0f) && wa.RadialRadius > 0.1f)
            {
                ContenderState? shooterContender = !inst.IsSpectatorShooter &&
                                                   inst.ShooterContenderId >= 0 &&
                                                   inst.ShooterContenderId < _sink.State.Contenders.Count
                    ? _sink.State.Contenders[inst.ShooterContenderId]
                    : null;
                int shooterEntityId = inst.IsSpectatorShooter
                    ? (int)(inst.ShooterStableId - 3000UL)
                    : inst.ShooterContenderId;

                _sink.ApplySplashDamage(
                    inst.Pos,
                    wa.RadialRadius,
                    wa.RadialDamage * inst.DamageScale,
                    wa.RadialHeat * inst.DamageScale,
                    inst.Def.VisualClass,
                    inst.WeaponId,
                    shooterContender,
                    inst.ShooterLabel,
                    inst.IsSpectatorShooter,
                    shooterEntityId,
                    ignoreStableId: inst.Def.ProximityIgnoreOwner ? inst.ShooterStableId : 0UL);
            }
        }

        private bool TryAcquireDownwardTarget(in LiveOrdnanceInstance inst, OrdnanceWhileAliveDef wa, out ulong stableId, out Vector3 aimPos)
        {
            stableId = 0;
            aimPos = Vector3.Zero;
            float maxRange = MathF.Max(10f, wa.TriggerScanRadius);
            float maxRangeSq = maxRange * maxRange;
            float minDownCos = MathF.Cos(Math.Clamp(wa.TargetConeDeg, 5f, 89f) * MathF.PI / 180f);
            float bestScore = float.PositiveInfinity;
            var state = _sink.State;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                ulong cStable = ArenaSession.ContenderStableIdBase + (ulong)c.Id;
                if (cStable == inst.ShooterStableId)
                {
                    continue;
                }
                if (!inst.IsSpectatorShooter && inst.ShooterContenderId >= 0 && state.AreAllies(inst.ShooterContenderId, c.Id))
                {
                    continue;
                }

                Vector3 targetPt = _sink.GetActorAimPosition(true, i);
                Vector3 delta = targetPt - inst.Pos;
                float d2 = delta.LengthSquared();
                if (d2 > maxRangeSq || d2 < 1e-3f)
                {
                    continue;
                }

                Vector3 dir = delta / MathF.Sqrt(d2);
                if (Vector3.Dot(dir, -Vector3.UnitY) < minDownCos)
                {
                    continue;
                }

                if (!_sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, targetPt.X, targetPt.Y, targetPt.Z))
                {
                    continue;
                }

                if (d2 < bestScore)
                {
                    bestScore = d2;
                    stableId = cStable;
                    aimPos = targetPt;
                }
            }

            // Never lock onto Neutral Spectators!
            for (int i = 0; i < state.Spectators.Spectators.Count; i++)
            {
                var s = state.Spectators.Spectators[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                ulong sStable = 3000UL + (ulong)s.Id;
                if (sStable == inst.ShooterStableId)
                {
                    continue;
                }

                Vector3 targetPt = _sink.GetActorAimPosition(false, i);
                Vector3 delta = targetPt - inst.Pos;
                float d2 = delta.LengthSquared();
                if (d2 > maxRangeSq || d2 < 1e-3f)
                {
                    continue;
                }

                Vector3 dir = delta / MathF.Sqrt(d2);
                if (Vector3.Dot(dir, -Vector3.UnitY) < minDownCos)
                {
                    continue;
                }

                if (!_sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, targetPt.X, targetPt.Y, targetPt.Z))
                {
                    continue;
                }

                if (d2 < bestScore)
                {
                    bestScore = d2;
                    stableId = sStable;
                    aimPos = targetPt;
                }
            }

            return stableId != 0;
        }

        private Vector3 AdvanceKinematics(ref LiveOrdnanceInstance inst, float dt, TerrainField terrain)
        {
            var def = inst.Def;
            switch (def.Motion)
            {
                case OrdnanceMotion.Ballistic:
                {
                    inst.Vel.Y -= 20f * def.GravityScale * dt;
                    return inst.Pos + inst.Vel * dt;
                }

                case OrdnanceMotion.RocketBoosted:
                {
                    float speed = inst.Vel.Length();
                    Vector3 dir = speed > 1e-4f ? inst.Vel / speed : Vector3.UnitZ;
                    if (inst.StageAge <= def.BurnTime && def.ThrustAccel > 0f)
                    {
                        float maxSpd = def.MaxSpeed > 0f ? def.MaxSpeed : 400f;
                        speed = MathF.Min(maxSpd, speed + def.ThrustAccel * dt);
                        inst.Vel = dir * speed;
                    }
                    else if (def.GravityScale > 0f)
                    {
                        inst.Vel.Y -= 20f * def.GravityScale * 0.25f * dt;
                    }
                    return inst.Pos + inst.Vel * dt;
                }

                case OrdnanceMotion.HomingMissile:
                {
                    float speed = inst.Vel.Length();
                    Vector3 dir = speed > 1e-4f ? inst.Vel / speed : Vector3.UnitZ;

                    if (TryResolveHomingTarget(ref inst, dir, out Vector3 targetPos))
                    {
                        Vector3 toTarget = targetPos - inst.Pos;
                        if (toTarget.LengthSquared() > 1e-4f)
                        {
                            Vector3 desiredDir = Vector3.Normalize(toTarget);
                            float maxTurn = MathF.Max(0.5f, def.TurnRateRad) * dt;
                            dir = RotateTowards(dir, desiredDir, maxTurn);
                        }
                    }

                    if (inst.StageAge <= def.BurnTime || def.BurnTime <= 0f)
                    {
                        float maxSpd = def.MaxSpeed > 0f ? def.MaxSpeed : 180f;
                        speed = MathF.Min(maxSpd, speed + def.ThrustAccel * dt);
                    }
                    inst.Vel = dir * speed;
                    return inst.Pos + inst.Vel * dt;
                }

                case OrdnanceMotion.LoiterOrbit:
                {
                    // Gently drift anchor toward nearest hostile within 120m so loitering drones track moving targets
                    if (TryFindNearestHostile(in inst, 120f, ignoreNeutralSpectators: true, out ulong targetId, out Vector3 targetPos))
                    {
                        inst.TargetStableId = targetId;
                        Vector3 toTarget = new Vector3(targetPos.X - inst.AnchorPos.X, 0f, targetPos.Z - inst.AnchorPos.Z);
                        float horizDist = toTarget.Length();
                        if (horizDist > 4f)
                        {
                            inst.AnchorPos += (toTarget / horizDist) * MathF.Min(horizDist, 10f * dt);
                        }
                    }

                    inst.OrbitAngle += def.LoiterOrbitSpeedRad * dt;
                    float targetX = inst.AnchorPos.X + MathF.Cos(inst.OrbitAngle) * def.LoiterOrbitRadius;
                    float targetZ = inst.AnchorPos.Z + MathF.Sin(inst.OrbitAngle) * def.LoiterOrbitRadius;
                    float groundY = terrain.SampleHeight(targetX, targetZ);
                    float desiredY = groundY + def.LoiterAltitudeAgl;
                    float nextY = inst.Pos.Y + (desiredY - inst.Pos.Y) * Math.Clamp(dt * 4.0f, 0f, 1f);
                    var nextPos = new Vector3(targetX, nextY, targetZ);
                    inst.Vel = (nextPos - inst.Pos) / MathF.Max(1e-4f, dt);
                    return nextPos;
                }

                case OrdnanceMotion.StationaryMine:
                default:
                    inst.Vel = Vector3.Zero;
                    return inst.Pos;
            }
        }

        private bool TryResolveHomingTarget(ref LiveOrdnanceInstance inst, Vector3 currentDir, out Vector3 targetPos)
        {
            targetPos = Vector3.Zero;
            if (inst.TargetStableId != 0 && _sink.TryResolveActor(inst.TargetStableId, out bool isContender, out int idx))
            {
                if (isContender)
                {
                    var c = _sink.State.Contenders[idx];
                    bool isAlly = !inst.IsSpectatorShooter && inst.ShooterContenderId >= 0 && _sink.State.AreAllies(inst.ShooterContenderId, c.Id);
                    if (c.IsGroundedActive && !isAlly)
                    {
                        Vector3 candidatePos = _sink.GetActorAimPosition(true, idx);
                        if (_sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, candidatePos.X, candidatePos.Y, candidatePos.Z))
                        {
                            targetPos = candidatePos;
                            return true;
                        }
                    }
                }
                else
                {
                    var s = _sink.State.Spectators.Spectators[idx];
                    if (s.Alive && s.Stance != SpectatorStance.Neutral)
                    {
                        Vector3 candidatePos = _sink.GetActorAimPosition(false, idx);
                        if (_sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, candidatePos.X, candidatePos.Y, candidatePos.Z))
                        {
                            targetPos = candidatePos;
                            return true;
                        }
                    }
                }
            }

            float range = inst.Def.SeekerRange > 0f ? inst.Def.SeekerRange : 180f;
            float minCos = MathF.Cos(Math.Clamp(inst.Def.SeekerConeDeg * 0.5f, 10f, 179f) * MathF.PI / 180f);
            float bestDistSq = range * range;
            ulong bestId = 0;
            var state = _sink.State;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                ulong cStable = ArenaSession.ContenderStableIdBase + (ulong)c.Id;
                if (cStable == inst.ShooterStableId)
                {
                    continue;
                }
                if (!inst.IsSpectatorShooter && inst.ShooterContenderId >= 0 && state.AreAllies(inst.ShooterContenderId, c.Id))
                {
                    continue;
                }
                Vector3 pt = _sink.GetActorAimPosition(true, i);
                Vector3 d = pt - inst.Pos;
                float d2 = d.LengthSquared();
                if (d2 > bestDistSq || d2 < 1e-4f)
                {
                    continue;
                }
                if (Vector3.Dot(d / MathF.Sqrt(d2), currentDir) >= minCos &&
                    _sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, pt.X, pt.Y, pt.Z))
                {
                    bestDistSq = d2;
                    bestId = cStable;
                    targetPos = pt;
                }
            }

            for (int i = 0; i < state.Spectators.Spectators.Count; i++)
            {
                var s = state.Spectators.Spectators[i];
                if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                ulong sStable = ArenaSession.SpectatorStableIdBase + (ulong)s.Id;
                if (sStable == inst.ShooterStableId)
                {
                    continue;
                }
                Vector3 pt = _sink.GetActorAimPosition(false, i);
                Vector3 d = pt - inst.Pos;
                float d2 = d.LengthSquared();
                if (d2 > bestDistSq || d2 < 1e-4f)
                {
                    continue;
                }
                if (Vector3.Dot(d / MathF.Sqrt(d2), currentDir) >= minCos &&
                    _sink.HasLineOfSight(inst.Pos.X, inst.Pos.Y, inst.Pos.Z, pt.X, pt.Y, pt.Z))
                {
                    bestDistSq = d2;
                    bestId = sStable;
                    targetPos = pt;
                }
            }

            if (bestId != 0)
            {
                inst.TargetStableId = bestId;
                return true;
            }

            return false;
        }

        private bool TryFindNearestHostile(
            in LiveOrdnanceInstance inst,
            float maxRadius,
            bool ignoreNeutralSpectators,
            out ulong stableId,
            out Vector3 targetPos)
        {
            stableId = 0;
            targetPos = Vector3.Zero;
            float bestDistSq = maxRadius * maxRadius;
            var state = _sink.State;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (!c.IsGroundedActive)
                {
                    continue;
                }
                ulong cStable = ArenaSession.ContenderStableIdBase + (ulong)c.Id;
                if (inst.Def.ProximityIgnoreOwner && cStable == inst.ShooterStableId)
                {
                    continue;
                }
                if (cStable == inst.ShooterStableId && inst.Age < 0.3f)
                {
                    continue;
                }
                if (!inst.IsSpectatorShooter && inst.ShooterContenderId >= 0 && inst.ShooterContenderId != c.Id && state.AreAllies(inst.ShooterContenderId, c.Id))
                {
                    continue;
                }

                Vector3 pt = _sink.GetActorAimPosition(true, i);
                float d2 = Vector3.DistanceSquared(inst.Pos, pt);
                // Allow horizontal proximity trigger for mines even on tall walkers
                float dx = pt.X - inst.Pos.X;
                float dz = pt.Z - inst.Pos.Z;
                float dy = MathF.Abs(pt.Y - inst.Pos.Y);
                float effectiveDistSq = dx * dx + dz * dz;
                if (dy <= maxRadius + c.Grid.Spec.HalfHeight && effectiveDistSq <= bestDistSq && d2 <= (maxRadius + c.Grid.Spec.HalfHeight + 1.5f) * (maxRadius + c.Grid.Spec.HalfHeight + 1.5f))
                {
                    bestDistSq = effectiveDistSq;
                    stableId = cStable;
                    targetPos = pt;
                }
            }

            if (!ignoreNeutralSpectators)
            {
                for (int i = 0; i < state.Spectators.Spectators.Count; i++)
                {
                    var s = state.Spectators.Spectators[i];
                    if (!s.Alive || s.Stance == SpectatorStance.Neutral)
                    {
                        continue;
                    }
                    ulong sStable = 3000UL + (ulong)s.Id;
                    if (sStable == inst.ShooterStableId)
                    {
                        continue;
                    }
                    Vector3 pt = _sink.GetActorAimPosition(false, i);
                    float d2 = Vector3.DistanceSquared(inst.Pos, pt);
                    if (d2 <= bestDistSq)
                    {
                        bestDistSq = d2;
                        stableId = sStable;
                        targetPos = pt;
                    }
                }
            }

            return stableId != 0;
        }

        private bool SweepDynamicProjectile(int slotIndex, Vector3 nextPos, TerrainField terrain)
        {
            ref var inst = ref _pool[slotIndex];
            Vector3 segStart = inst.Pos;
            Vector3 segDelta = nextPos - segStart;
            float segLen = segDelta.Length();
            if (segLen < 1e-5f)
            {
                inst.Pos = nextPos;
                return false;
            }

            Vector3 dir = segDelta / segLen;
            _sink.PrewarmBuildingRayTiles(segStart, dir, segLen);
            Vector3 castOrigin = segStart;
            float remaining = segLen;
            bool skipSelf = inst.Age < 0.25f;

            for (int hop = 0; hop < 4 && remaining > 1e-4f; hop++)
            {
                var rayHit = _sink.World.CastRayClosest(
                    (castOrigin.X, castOrigin.Y, castOrigin.Z),
                    (dir.X * remaining, dir.Y * remaining, dir.Z * remaining));

                float boxDist = remaining + 1f;
                bool hitBox = false;
                ulong hitStableId = 0;
                Vector3 boxPoint = Vector3.Zero;
                Vector3 boxNormal = -dir;

                if (rayHit.Hit)
                {
                    boxPoint = new Vector3(rayHit.Point.X, rayHit.Point.Y, rayHit.Point.Z);
                    float hitDistFromStart = Vector3.Distance(segStart, boxPoint);
                    if ((skipSelf && rayHit.StableId == inst.ShooterStableId) ||
                        (inst.LastPenetratedStableId != 0 && rayHit.StableId == inst.LastPenetratedStableId))
                    {
                        float advance = Vector3.Distance(castOrigin, boxPoint) + 0.12f;
                        castOrigin += dir * advance;
                        remaining -= advance;
                        continue;
                    }

                    hitBox = true;
                    hitStableId = rayHit.StableId;
                    boxDist = hitDistFromStart;
                    Vector3 rn = new(rayHit.Normal.X, rayHit.Normal.Y, rayHit.Normal.Z);
                    if (rn.LengthSquared() > 1e-4f)
                    {
                        boxNormal = Vector3.Normalize(rn);
                    }
                }

                float analyticLimit = hitBox ? Vector3.Distance(castOrigin, boxPoint) : remaining;
                if (analyticLimit > 1e-4f &&
                    _sink.TryRaycastNonResidentStatic(
                        castOrigin,
                        dir,
                        analyticLimit,
                        out ulong nonResStableId,
                        out Vector3 nonResPt,
                        out Vector3 nonResNormal,
                        out _))
                {
                    float nonResDistFromStart = Vector3.Distance(segStart, nonResPt);
                    if (!hitBox || nonResDistFromStart < boxDist)
                    {
                        hitBox = true;
                        hitStableId = nonResStableId;
                        boxPoint = nonResPt;
                        boxNormal = nonResNormal.LengthSquared() > 1e-4f ? Vector3.Normalize(nonResNormal) : -dir;
                        boxDist = nonResDistFromStart;
                    }
                }

                bool hitTerrain = terrain.Raycast(
                    segStart.X, segStart.Y, segStart.Z,
                    dir.X, dir.Y, dir.Z,
                    MathF.Min(segLen, boxDist),
                    out float tx, out float ty, out float tz, out float terrainDist);

                float solidDist = (hitTerrain && (!hitBox || terrainDist <= boxDist))
                    ? terrainDist
                    : (hitBox ? MathF.Min(segLen, boxDist) : segLen);

                if (_sink.TryHitAirborneTarget(
                        segStart,
                        dir,
                        solidDist,
                        inst.ShooterStableId,
                        out ulong airStableId,
                        out float airDist,
                        out Vector3 airHitPt,
                        out Vector3 airNormal) &&
                    airDist < solidDist)
                {
                    ContenderState? shooterContender = !inst.IsSpectatorShooter &&
                        inst.ShooterContenderId >= 0 &&
                        inst.ShooterContenderId < _sink.State.Contenders.Count
                        ? _sink.State.Contenders[inst.ShooterContenderId]
                        : null;
                    float directDmg = inst.Def.DirectDamage > 0f ? inst.Def.DirectDamage : inst.Def.SplashDamage;
                    _sink.ApplyAirborneTargetImpact(
                        airStableId,
                        airHitPt,
                        dir,
                        directDmg * inst.DamageScale,
                        shooterContender,
                        inst.IsSpectatorShooter,
                        inst.ShooterContenderId);
                    inst.Pos = airHitPt;
                    HandleProjectileImpact(
                        slotIndex,
                        HitTargetKind.StaticCover,
                        (int)airStableId,
                        airStableId,
                        airHitPt,
                        airNormal,
                        dir);
                    return !inst.Active;
                }

                if (hitTerrain && (!hitBox || terrainDist <= boxDist))
                {
                    var hitPt = new Vector3(tx, ty, tz);
                    var (tnx, tny, tnz) = terrain.SampleNormal(tx, tz);
                    var normal = new Vector3(tnx, tny, tnz);
                    inst.Pos = hitPt;
                    HandleProjectileImpact(slotIndex, HitTargetKind.Terrain, -1, 0UL, hitPt, normal, dir);
                    return !inst.Active;
                }

                if (hitBox)
                {
                    if (_sink.TryResolveActor(hitStableId, out bool isContender, out int actorIdx))
                    {
                        if (inst.PenetrationsUsed < inst.Def.MaxPenetrations)
                        {
                            ApplyActorDirectHit(in inst, hitStableId, boxPoint, dir);
                            inst.PenetrationsUsed++;
                            inst.DamageScale *= inst.Def.PenetrationDamageDecay;
                            inst.LastPenetratedStableId = hitStableId;
                            float advance = Vector3.Distance(castOrigin, boxPoint) + 0.15f;
                            castOrigin += dir * advance;
                            remaining -= advance;
                            continue;
                        }

                        inst.Pos = boxPoint;
                        int targetId = isContender
                            ? _sink.State.Contenders[actorIdx].Id
                            : _sink.State.Spectators.Spectators[actorIdx].Id;
                        HandleProjectileImpact(
                            slotIndex,
                            isContender ? HitTargetKind.Contender : HitTargetKind.Spectator,
                            targetId,
                            hitStableId,
                            boxPoint,
                            boxNormal,
                            dir);
                        return !inst.Active;
                    }

                    bool isTerrainTile = Box3DPhysicsTileSync.IsTerrainGroundStableId(_sink.State.Terrain, hitStableId);
                    inst.Pos = boxPoint;
                    HandleProjectileImpact(
                        slotIndex,
                        isTerrainTile ? HitTargetKind.Terrain : HitTargetKind.StaticCover,
                        isTerrainTile ? -1 : (int)hitStableId,
                        isTerrainTile ? 0UL : hitStableId,
                        boxPoint,
                        boxNormal,
                        dir);
                    return !inst.Active;
                }

                break;
            }

            inst.Pos = nextPos;
            return false;
        }

        private void HandleProjectileImpact(
            int slotIndex,
            HitTargetKind targetKind,
            int targetId,
            ulong targetStableId,
            Vector3 hitPoint,
            Vector3 surfaceNormal,
            Vector3 shotDir)
        {
            ref var inst = ref _pool[slotIndex];
            var def = inst.Def;

            for (int t = 0; t < def.Triggers.Length; t++)
            {
                var tr = def.Triggers[t];
                if (tr.Kind != OrdnanceTriggerKind.Impact)
                {
                    continue;
                }
                if (inst.StageAge < tr.MinAge)
                {
                    continue;
                }

                ExecuteTriggerRule(slotIndex, tr, targetKind, targetId, targetStableId, hitPoint, surfaceNormal, shotDir);
                return;
            }

            // Default fallback on impact if no explicit Impact rule exists
            ExecuteDetonate(slotIndex, targetKind, targetId, targetStableId, hitPoint, surfaceNormal, shotDir, burstIndex: 0);
        }

        private void EvaluatePostStepTriggers(int slotIndex, Vector3 prevVel, TerrainField terrain)
        {
            ref var inst = ref _pool[slotIndex];
            if (!inst.Active)
            {
                return;
            }

            var def = inst.Def;
            for (int t = 0; t < def.Triggers.Length; t++)
            {
                var tr = def.Triggers[t];
                if (inst.StageAge < tr.MinAge)
                {
                    continue;
                }

                switch (tr.Kind)
                {
                    case OrdnanceTriggerKind.StageElapsed:
                        if (inst.StageAge >= tr.Threshold)
                        {
                            Vector3 dir = inst.Vel.LengthSquared() > 1e-4f ? Vector3.Normalize(inst.Vel) : Vector3.UnitZ;
                            ExecuteTriggerRule(slotIndex, tr, HitTargetKind.Terrain, -1, 0UL, inst.Pos, Vector3.UnitY, dir);
                            return;
                        }
                        break;

                    case OrdnanceTriggerKind.Timeout:
                        if (inst.StageAge >= tr.Threshold)
                        {
                            Vector3 dir = inst.Vel.LengthSquared() > 1e-4f ? Vector3.Normalize(inst.Vel) : -Vector3.UnitY;
                            ExecuteTriggerRule(slotIndex, tr, HitTargetKind.Terrain, -1, 0UL, inst.Pos, Vector3.UnitY, dir);
                            return;
                        }
                        break;

                    case OrdnanceTriggerKind.Apex:
                        if (inst.Vel.Y <= 0f && (prevVel.Y > 0f || inst.StageAge >= MathF.Max(0.15f, tr.MinAge)))
                        {
                            Vector3 dir = inst.Vel.LengthSquared() > 1e-4f ? Vector3.Normalize(inst.Vel) : Vector3.UnitZ;
                            ExecuteTriggerRule(slotIndex, tr, HitTargetKind.Terrain, -1, 0UL, inst.Pos, Vector3.UnitY, dir);
                            return;
                        }
                        break;

                    case OrdnanceTriggerKind.Altitude:
                    {
                        float agl = inst.Pos.Y - terrain.SampleHeight(inst.Pos.X, inst.Pos.Z);
                        if (agl <= tr.Threshold)
                        {
                            Vector3 dir = inst.Vel.LengthSquared() > 1e-4f ? Vector3.Normalize(inst.Vel) : -Vector3.UnitY;
                            ExecuteTriggerRule(slotIndex, tr, HitTargetKind.Terrain, -1, 0UL, inst.Pos, Vector3.UnitY, dir);
                            return;
                        }
                        break;
                    }

                    case OrdnanceTriggerKind.Proximity:
                        if (inst.Armed && TryFindNearestHostile(in inst, tr.Threshold, ignoreNeutralSpectators: true, out ulong proxTarget, out Vector3 proxPos))
                        {
                            Vector3 dir = (proxPos - inst.Pos).LengthSquared() > 1e-4f
                                ? Vector3.Normalize(proxPos - inst.Pos)
                                : Vector3.UnitY;
                            ExecuteTriggerRule(slotIndex, tr, HitTargetKind.Terrain, -1, proxTarget, inst.Pos, Vector3.UnitY, dir);
                            return;
                        }
                        break;
                }
            }

            if (def.MaxLifetime > 0f && inst.StageAge >= def.MaxLifetime)
            {
                EmitNetEvent(in inst, OrdnanceEventKind.Expired);
                FreeSlot(slotIndex);
            }
        }

        private void ExecuteTriggerRule(
            int slotIndex,
            OrdnanceTriggerRule rule,
            HitTargetKind targetKind,
            int targetId,
            ulong targetStableId,
            Vector3 pos,
            Vector3 normal,
            Vector3 shotDir)
        {
            ref var inst = ref _pool[slotIndex];
            switch (rule.Action)
            {
                case OrdnanceTriggerAction.Detonate:
                    ExecuteDetonate(slotIndex, targetKind, targetId, targetStableId, pos, normal, shotDir, burstIndex: 0);
                    break;

                case OrdnanceTriggerAction.Fizzle:
                    EmitNetEvent(in inst, OrdnanceEventKind.Expired);
                    FreeSlot(slotIndex);
                    break;

                case OrdnanceTriggerAction.Transition:
                {
                    if (rule.ChildNode is null || inst.Depth + 1 >= OrdnanceNodeDef.MaxAllowedDepth)
                    {
                        ExecuteDetonate(slotIndex, targetKind, targetId, targetStableId, pos, normal, shotDir, burstIndex: 0);
                        return;
                    }

                    var childDef = rule.ChildNode;
                    Vector3 childPos = pos;
                    Vector3 childVel = shotDir * childDef.InitialSpeed;

                    bool keepTarget = true;
                    if (childDef.Motion == OrdnanceMotion.StationaryMine)
                    {
                        float gh = _sink.State.Terrain.SampleHeight(pos.X, pos.Z);
                        if (targetKind is HitTargetKind.Contender or HitTargetKind.Spectator || pos.Y > gh + 3.0f)
                        {
                            childPos = new Vector3(pos.X, gh + 0.25f, pos.Z);
                        }
                        else
                        {
                            childPos = pos + normal * 0.25f;
                        }
                        childVel = Vector3.Zero;
                    }
                    else if (childDef.Motion == OrdnanceMotion.HomingMissile && inst.TargetStableId != 0)
                    {
                        if (_sink.TryResolveActor(inst.TargetStableId, out bool ic, out int idx))
                        {
                            Vector3 tPos = _sink.GetActorAimPosition(ic, idx);
                            if ((tPos - pos).LengthSquared() > 1e-3f &&
                                _sink.HasLineOfSight(pos.X, pos.Y, pos.Z, tPos.X, tPos.Y, tPos.Z))
                            {
                                childVel = Vector3.Normalize(tPos - pos) * childDef.InitialSpeed;
                            }
                            else
                            {
                                keepTarget = false;
                            }
                        }
                        else
                        {
                            keepTarget = false;
                        }
                    }

                    // Capture parent metadata before freeing
                    int parentId = inst.OrdnanceId;
                    byte childDepth = (byte)(inst.Depth + 1);
                    ulong shooterStableId = inst.ShooterStableId;
                    int shooterContenderId = inst.ShooterContenderId;
                    bool isSpec = inst.IsSpectatorShooter;
                    string shooterLabel = inst.ShooterLabel;
                    string weaponId = inst.WeaponId;
                    ProceduralWeaponKey? key = inst.WeaponKey;
                    Vector3 originPos = inst.ShooterOriginPos;
                    ulong tgt = keepTarget ? inst.TargetStableId : 0UL;
                    float scale = inst.DamageScale;

                    FreeSlot(slotIndex);
                    SpawnInstance(
                        parentId,
                        childDepth,
                        childDef,
                        shooterStableId,
                        shooterContenderId,
                        isSpec,
                        shooterLabel,
                        weaponId,
                        key,
                        childPos,
                        childVel,
                        normal,
                        originPos,
                        tgt,
                        scale,
                        OrdnanceEventKind.StageTransition,
                        createdStep: _stepCounter);
                    break;
                }

                case OrdnanceTriggerAction.Split:
                {
                    if (rule.ChildNode is null || inst.Depth + 1 >= OrdnanceNodeDef.MaxAllowedDepth)
                    {
                        ExecuteDetonate(slotIndex, targetKind, targetId, targetStableId, pos, normal, shotDir, burstIndex: 0);
                        return;
                    }

                    var childDef = rule.ChildNode;
                    int count = Math.Clamp(rule.SplitCount, 1, OrdnanceNodeDef.MaxShotSubSpawnBudget);
                    float coneRad = Math.Clamp(rule.SplitConeDeg, 5f, 170f) * MathF.PI / 180f;

                    int parentId = inst.OrdnanceId;
                    byte childDepth = (byte)(inst.Depth + 1);
                    ulong shooterStableId = inst.ShooterStableId;
                    int shooterContenderId = inst.ShooterContenderId;
                    bool isSpec = inst.IsSpectatorShooter;
                    string shooterLabel = inst.ShooterLabel;
                    string weaponId = inst.WeaponId;
                    ProceduralWeaponKey? key = inst.WeaponKey;
                    Vector3 originPos = inst.ShooterOriginPos;
                    ulong tgt = inst.TargetStableId;
                    float scale = inst.DamageScale;

                    EmitNetEvent(in inst, OrdnanceEventKind.Split);
                    FreeSlot(slotIndex);

                    Vector3 forwardBase = new Vector3(shotDir.X, 0f, shotDir.Z);
                    forwardBase = forwardBase.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(forwardBase * 0.85f - Vector3.UnitY * 0.55f)
                        : -Vector3.UnitY;

                    if (targetKind is HitTargetKind.Terrain or HitTargetKind.StaticCover or HitTargetKind.Contender)
                    {
                        if (childDef.Motion == OrdnanceMotion.Ballistic && Vector3.Dot(shotDir, normal) < 0f)
                        {
                            forwardBase = Vector3.Normalize(Vector3.Reflect(shotDir, normal) + normal * 0.35f);
                        }
                    }

                    var rng = _sink.State.Rng;
                    for (int k = 0; k < count; k++)
                    {
                        float frac = count == 1 ? 0f : (k / (float)count) * MathF.Tau;
                        float radial = coneRad * (0.35f + 0.65f * ((k % 3 + 1) / 3f));
                        float yawOff = MathF.Cos(frac) * radial + ((float)rng.NextDouble() - 0.5f) * 0.08f;
                        float pitchOff = MathF.Sin(frac) * radial * 0.5f;
                        Vector3 cDir = ApplySpread(forwardBase, yawOff, pitchOff);
                        Vector3 cPos = pos + normal * 0.25f;
                        Vector3 cVel = cDir * childDef.InitialSpeed;

                        SpawnInstance(
                            parentId,
                            childDepth,
                            childDef,
                            shooterStableId,
                            shooterContenderId,
                            isSpec,
                            shooterLabel,
                            weaponId,
                            key,
                            cPos,
                            cVel,
                            normal,
                            originPos,
                            tgt,
                            scale,
                            OrdnanceEventKind.Spawned,
                            createdStep: _stepCounter);
                    }
                    break;
                }
            }
        }

        private void ExecuteDetonate(
            int slotIndex,
            HitTargetKind targetKind,
            int targetId,
            ulong targetStableId,
            Vector3 hitPoint,
            Vector3 surfaceNormal,
            Vector3 shotDir,
            int burstIndex)
        {
            ref var inst = ref _pool[slotIndex];
            var def = inst.Def;

            ContenderState? shooterContender = !inst.IsSpectatorShooter &&
                                               inst.ShooterContenderId >= 0 &&
                                               inst.ShooterContenderId < _sink.State.Contenders.Count
                ? _sink.State.Contenders[inst.ShooterContenderId]
                : null;
            int shooterEntityId = inst.IsSpectatorShooter
                ? (int)(inst.ShooterStableId - 3000UL)
                : inst.ShooterContenderId;

            ulong directIgnoreId = 0;
            if (targetKind is HitTargetKind.Contender or HitTargetKind.Spectator && targetStableId != 0)
            {
                directIgnoreId = targetStableId;
                ApplyActorDirectHit(in inst, targetStableId, hitPoint, shotDir);
            }
            else if (targetKind == HitTargetKind.Terrain)
            {
                bool allowCrater = !def.CraterFirstBurstOnly || burstIndex == 0;
                if (allowCrater && (def.CraterRadius > 0f || def.ScorchRadius > 0f))
                {
                    _sink.StampTerrainImpact(hitPoint.X, hitPoint.Z, def.CraterRadius, def.CraterDepth, def.ScorchRadius);
                }
                _sink.EmitNonActorHit(
                    HitTargetKind.Terrain,
                    -1,
                    hitPoint,
                    surfaceNormal,
                    inst.ShooterOriginPos,
                    def.VisualClass,
                    inst.WeaponId,
                    def.IsAirburst,
                    inst.IsSpectatorShooter,
                    shooterEntityId);
            }
            else
            {
                bool isCameraDrone = TargetStableIds.IsCameraDrone(targetStableId);
                if (isCameraDrone)
                {
                    directIgnoreId = targetStableId;
                }
                else if (targetStableId == ArenaSession.StadiumFootballStableId)
                {
                    Vector3 ballShotDir = inst.Vel.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(inst.Vel)
                        : Vector3.UnitZ;
                    ApplyActorDirectHit(in inst, targetStableId, hitPoint, ballShotDir);
                }
                else if (targetKind == HitTargetKind.StaticCover)
                {
                    if (Box3DPhysicsTileSync.IsBuildingTileStableId(targetStableId))
                    {
                        directIgnoreId = targetStableId;
                        _sink.ApplyBuildingImpact(targetStableId, hitPoint, MathF.Max(1.8f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * inst.DamageScale);
                    }
                    else if (Box3DPhysicsTileSync.IsTreeTileStableId(targetStableId))
                    {
                        directIgnoreId = targetStableId;
                        _sink.ApplyTreeImpact(targetStableId, hitPoint, MathF.Max(2.5f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * inst.DamageScale);
                    }
                    else if (Box3DPhysicsTileSync.IsFloodlightStableId(targetStableId))
                    {
                        _sink.ApplyFloodlightImpact(targetStableId, hitPoint, MathF.Max(2.2f, def.SplashRadius), def.DirectDamage * inst.DamageScale);
                    }
                    else if (Box3DPhysicsTileSync.IsCuratedPropTileStableId(targetStableId))
                    {
                        _sink.ApplyCuratedPropImpact(targetStableId, hitPoint, MathF.Max(1.8f, def.SplashRadius), def.DirectDamage * inst.DamageScale);
                    }
                }
                _sink.EmitNonActorHit(
                    HitTargetKind.StaticCover,
                    targetId,
                    hitPoint,
                    surfaceNormal,
                    inst.ShooterOriginPos,
                    def.VisualClass,
                    inst.WeaponId,
                    def.IsAirburst || isCameraDrone,
                    inst.IsSpectatorShooter,
                    shooterEntityId);
            }

            if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
            {
                if (targetKind != HitTargetKind.Terrain && (def.CraterRadius > 0f || def.ScorchRadius > 0f))
                {
                    float groundY = _sink.State.Terrain.SampleHeight(hitPoint.X, hitPoint.Z);
                    if (hitPoint.Y - groundY <= def.SplashRadius)
                    {
                        _sink.StampTerrainImpact(hitPoint.X, hitPoint.Z, def.CraterRadius * 0.8f, def.CraterDepth * 0.7f, def.ScorchRadius);
                    }
                }

                _sink.ApplySplashDamage(
                    hitPoint,
                    def.SplashRadius,
                    def.SplashDamage * inst.DamageScale,
                    def.HeatTransfer * inst.DamageScale,
                    def.VisualClass,
                    inst.WeaponId,
                    shooterContender,
                    inst.ShooterLabel,
                    inst.IsSpectatorShooter,
                    shooterEntityId,
                    ignoreStableId: directIgnoreId);
            }

            EmitNetEvent(in inst, OrdnanceEventKind.Detonated);
            FreeSlot(slotIndex);
        }

        private void ApplyActorDirectHit(in LiveOrdnanceInstance inst, ulong targetStableId, Vector3 hitPoint, Vector3 shotDir)
        {
            ContenderState? shooterContender = !inst.IsSpectatorShooter &&
                                               inst.ShooterContenderId >= 0 &&
                                               inst.ShooterContenderId < _sink.State.Contenders.Count
                ? _sink.State.Contenders[inst.ShooterContenderId]
                : null;
            int shooterEntityId = inst.IsSpectatorShooter
                ? (int)(inst.ShooterStableId - 3000UL)
                : inst.ShooterContenderId;

            _sink.ApplyDirectHit(
                targetStableId,
                (hitPoint.X, hitPoint.Y, hitPoint.Z),
                shotDir,
                inst.ShooterOriginPos,
                inst.Def.VisualClass,
                inst.WeaponId,
                inst.Def.IsAirburst,
                inst.Def.DirectDamage * inst.DamageScale,
                inst.Def.HeatTransfer * inst.DamageScale,
                shooterContender,
                inst.ShooterLabel,
                inst.IsSpectatorShooter,
                shooterEntityId);
        }

        private void ResolveHitscanBeam(
            OrdnanceNodeDef def,
            Vector3 muzzle,
            Vector3 dir,
            float aimDist,
            Vector3 shooterPos,
            ulong shooterStableId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            int shooterEntityId,
            string weaponId,
            float damageScale,
            int burstIndex)
        {
            float range = MathF.Max(5f, def.Range);
            Vector3 castOrigin = muzzle;
            float remainingRange = range;
            float prewarmRange = range;
            if (_sink.State.Terrain.Raycast(muzzle.X, muzzle.Y, muzzle.Z, dir.X, dir.Y, dir.Z, range, out _, out _, out _, out float earlyTerrDist))
            {
                prewarmRange = MathF.Min(range, earlyTerrDist + 1.0f);
            }
            var earlyBoxHit = _sink.World.CastRayClosest(
                (muzzle.X, muzzle.Y, muzzle.Z),
                (dir.X * prewarmRange, dir.Y * prewarmRange, dir.Z * prewarmRange));
            if (earlyBoxHit.Hit && earlyBoxHit.StableId != shooterStableId)
            {
                float earlyBoxDist = Vector3.Distance(muzzle, new Vector3(earlyBoxHit.Point.X, earlyBoxHit.Point.Y, earlyBoxHit.Point.Z));
                prewarmRange = MathF.Min(prewarmRange, earlyBoxDist + 1.0f);
            }
            _sink.PrewarmBuildingRayTiles(muzzle, dir, prewarmRange);
            int penetrations = 0;
            ulong lastPenetratedId = 0;
            float currDmgScale = damageScale;

            bool hitAny = false;
            bool hitTerrain = false;
            float terrainHitX = 0f, terrainHitY = 0f, terrainHitZ = 0f;
            ulong hitStableId = 0;
            (float X, float Y, float Z) hitPoint = default;
            Vector3 hitNormal = -dir;

            for (int hop = 0; hop < 6 && remainingRange > 0.2f; hop++)
            {
                var rayHit = _sink.World.CastRayClosest(
                    (castOrigin.X, castOrigin.Y, castOrigin.Z),
                    (dir.X * remainingRange, dir.Y * remainingRange, dir.Z * remainingRange));

                float boxSegDist = rayHit.Hit
                    ? Vector3.Distance(castOrigin, new Vector3(rayHit.Point.X, rayHit.Point.Y, rayHit.Point.Z))
                    : remainingRange;

                bool isSelfOrPenetrated = rayHit.Hit &&
                    (rayHit.StableId == shooterStableId || (lastPenetratedId != 0 && rayHit.StableId == lastPenetratedId));
                if (isSelfOrPenetrated)
                {
                    float skip = MathF.Max(0.15f, boxSegDist + 0.08f);
                    float skipCheckDist = MathF.Min(remainingRange, skip);
                    if (_sink.State.Terrain.Raycast(
                            castOrigin.X, castOrigin.Y, castOrigin.Z,
                            dir.X, dir.Y, dir.Z,
                            skipCheckDist,
                            out float sTx, out float sTy, out float sTz, out float sTDist))
                    {
                        bool hitOrdPre = TryHitInterceptableOrdnance(castOrigin, dir, sTDist, shooterStableId, out int ordSlotPre, out float ordDistPre, out Vector3 ordHitPre) &&
                            ordDistPre < sTDist;
                        bool hitAirPre = _sink.TryHitAirborneTarget(castOrigin, dir, hitOrdPre ? ordDistPre : sTDist, shooterStableId, out ulong airPreId, out float airPreDist, out Vector3 airPrePt, out Vector3 airPreNormal) &&
                            airPreDist < (hitOrdPre ? ordDistPre : sTDist);

                        if (hitAirPre)
                        {
                            _sink.ApplyAirborneTargetImpact(airPreId, airPrePt, dir, def.DirectDamage * currDmgScale, shooterContender, isSpectatorShooter, shooterEntityId);
                            _sink.EmitNonActorHit(HitTargetKind.StaticCover, (int)airPreId, airPrePt, airPreNormal, shooterPos, def.VisualClass, weaponId, isAirburst: true, isSpectatorShooter, shooterEntityId);
                            if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
                            {
                                _sink.ApplySplashDamage(airPrePt, def.SplashRadius, def.SplashDamage * currDmgScale, def.HeatTransfer * currDmgScale, def.VisualClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId: airPreId);
                            }
                            _sink.EmitTracer(muzzle, airPrePt, def.ColorRgba, def.TracerTtl, def.VisualClass, weaponId, isSpectatorShooter, shooterEntityId);
                            return;
                        }
                        if (!hitOrdPre)
                        {
                            hitTerrain = true;
                            terrainHitX = sTx;
                            terrainHitY = sTy;
                            terrainHitZ = sTz;
                            hitAny = false;
                            break;
                        }
                        ref var targetOrdPre = ref _pool[ordSlotPre];
                        targetOrdPre.Hp -= def.DirectDamage * currDmgScale;
                        if (targetOrdPre.Hp <= 0f)
                        {
                            EmitNetEvent(in targetOrdPre, OrdnanceEventKind.Intercepted);
                            FreeSlot(ordSlotPre);
                        }
                        _sink.EmitNonActorHit(HitTargetKind.StaticCover, -1, ordHitPre, -dir, shooterPos, def.VisualClass, weaponId, isAirburst: true, isSpectatorShooter, shooterEntityId);
                        _sink.EmitTracer(muzzle, ordHitPre, def.ColorRgba, def.TracerTtl, def.VisualClass, weaponId, isSpectatorShooter, shooterEntityId);
                        return;
                    }

                    castOrigin += dir * skip;
                    remainingRange = MathF.Max(0f, remainingRange - skip);
                    continue;
                }

                bool hasStaticOrBoxHit = rayHit.Hit;
                ulong effectiveStableId = rayHit.StableId;
                (float X, float Y, float Z) effectivePoint = rayHit.Point;
                Vector3 effectiveNormal = new(rayHit.Normal.X, rayHit.Normal.Y, rayHit.Normal.Z);

                if (boxSegDist > 1e-4f &&
                    _sink.TryRaycastNonResidentStatic(
                        castOrigin,
                        dir,
                        boxSegDist,
                        out ulong nonResStableId,
                        out Vector3 nonResPt,
                        out Vector3 nonResNormal,
                        out float nonResDist) &&
                    (!hasStaticOrBoxHit || nonResDist < boxSegDist))
                {
                    hasStaticOrBoxHit = true;
                    boxSegDist = nonResDist;
                    effectiveStableId = nonResStableId;
                    effectivePoint = (nonResPt.X, nonResPt.Y, nonResPt.Z);
                    effectiveNormal = nonResNormal;
                }

                bool hitTerrainSeg = _sink.State.Terrain.Raycast(
                    castOrigin.X, castOrigin.Y, castOrigin.Z,
                    dir.X, dir.Y, dir.Z,
                    boxSegDist,
                    out float stx, out float sty, out float stz, out float terrainSegDist);
                float solidSegDist = (hitTerrainSeg && terrainSegDist <= boxSegDist) ? terrainSegDist : boxSegDist;

                // Check interceptable airborne ordnance and camera drones strictly before any solid terrain/Box3D hit
                bool hitOrd = TryHitInterceptableOrdnance(castOrigin, dir, solidSegDist, shooterStableId, out int ordSlot, out float ordDist, out Vector3 ordHitPt) &&
                    ordDist < solidSegDist;
                float airLimit = hitOrd ? ordDist : solidSegDist;
                if (_sink.TryHitAirborneTarget(castOrigin, dir, airLimit, shooterStableId, out ulong airStableId, out float airDist, out Vector3 airHitPt, out Vector3 airNormal) &&
                    airDist < airLimit)
                {
                    _sink.ApplyAirborneTargetImpact(
                        airStableId,
                        airHitPt,
                        dir,
                        def.DirectDamage * currDmgScale,
                        shooterContender,
                        isSpectatorShooter,
                        shooterEntityId);
                    _sink.EmitNonActorHit(
                        HitTargetKind.StaticCover,
                        (int)airStableId,
                        airHitPt,
                        airNormal,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        isAirburst: true,
                        isSpectatorShooter,
                        shooterEntityId);
                    if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
                    {
                        _sink.ApplySplashDamage(airHitPt, def.SplashRadius, def.SplashDamage * currDmgScale, def.HeatTransfer * currDmgScale, def.VisualClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId: airStableId);
                    }
                    _sink.EmitTracer(muzzle, airHitPt, def.ColorRgba, def.TracerTtl, def.VisualClass, weaponId, isSpectatorShooter, shooterEntityId);
                    return;
                }

                if (hitOrd)
                {
                    ref var targetOrd = ref _pool[ordSlot];
                    targetOrd.Hp -= def.DirectDamage * currDmgScale;
                    if (targetOrd.Hp <= 0f)
                    {
                        EmitNetEvent(in targetOrd, OrdnanceEventKind.Intercepted);
                        FreeSlot(ordSlot);
                    }
                    _sink.EmitNonActorHit(
                        HitTargetKind.StaticCover,
                        -1,
                        ordHitPt,
                        -dir,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        isAirburst: true,
                        isSpectatorShooter,
                        shooterEntityId);
                    _sink.EmitTracer(muzzle, ordHitPt, def.ColorRgba, def.TracerTtl, def.VisualClass, weaponId, isSpectatorShooter, shooterEntityId);
                    return;
                }

                if (hitTerrainSeg && (!hasStaticOrBoxHit || terrainSegDist <= boxSegDist))
                {
                    hitTerrain = true;
                    terrainHitX = stx;
                    terrainHitY = sty;
                    terrainHitZ = stz;
                    hitAny = false;
                    break;
                }

                if (!hasStaticOrBoxHit)
                {
                    break;
                }

                var ptVec = new Vector3(effectivePoint.X, effectivePoint.Y, effectivePoint.Z);
                if (_sink.TryResolveActor(effectiveStableId, out _, out _) && penetrations < def.MaxPenetrations)
                {
                    _sink.ApplyDirectHit(
                        effectiveStableId,
                        effectivePoint,
                        dir,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        def.IsAirburst,
                        def.DirectDamage * currDmgScale,
                        def.HeatTransfer * currDmgScale,
                        shooterContender,
                        shooterLabel,
                        isSpectatorShooter,
                        shooterEntityId);
                    penetrations++;
                    currDmgScale *= def.PenetrationDamageDecay;
                    lastPenetratedId = effectiveStableId;
                    float skip = MathF.Max(0.25f, Vector3.Distance(castOrigin, ptVec) + 0.12f);
                    castOrigin += dir * skip;
                    remainingRange = MathF.Max(0f, remainingRange - skip);
                    continue;
                }

                if (Box3DPhysicsTileSync.IsTerrainGroundStableId(_sink.State.Terrain, effectiveStableId))
                {
                    hitTerrain = true;
                    terrainHitX = effectivePoint.X;
                    terrainHitY = effectivePoint.Y;
                    terrainHitZ = effectivePoint.Z;
                    hitAny = false;
                    break;
                }

                hitAny = true;
                hitStableId = effectiveStableId;
                hitPoint = effectivePoint;
                if (effectiveNormal.LengthSquared() > 1e-4f)
                {
                    hitNormal = Vector3.Normalize(effectiveNormal);
                }
                break;
            }

            Vector3 endPt;
            if (hitTerrain)
            {
                float tx = terrainHitX;
                float ty = terrainHitY;
                float tz = terrainHitZ;
                endPt = new Vector3(tx, ty, tz);
                bool allowCrater = !def.CraterFirstBurstOnly || burstIndex == 0;
                if (allowCrater && (def.CraterRadius > 0f || def.ScorchRadius > 0f))
                {
                    _sink.StampTerrainImpact(tx, tz, def.CraterRadius, def.CraterDepth, def.ScorchRadius);
                }

                var (tnx, tny, tnz) = _sink.State.Terrain.SampleNormal(tx, tz);
                _sink.EmitNonActorHit(
                    HitTargetKind.Terrain,
                    -1,
                    endPt,
                    new Vector3(tnx, tny, tnz),
                    shooterPos,
                    def.VisualClass,
                    weaponId,
                    isAirburst: false,
                    isSpectatorShooter,
                    shooterEntityId);

                if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
                {
                    _sink.ApplySplashDamage(endPt, def.SplashRadius, def.SplashDamage * currDmgScale, def.HeatTransfer * currDmgScale, def.VisualClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId: 0UL);
                }

                SpawnHitscanImpactChildren(def, endPt, new Vector3(tnx, tny, tnz), dir, shooterStableId, shooterContender, shooterLabel, isSpectatorShooter, shooterPos, weaponId, currDmgScale);
            }
            else
            {
                endPt = hitAny
                    ? new Vector3(hitPoint.X, hitPoint.Y, hitPoint.Z)
                    : muzzle + dir * range;

                if (hitAny && hitStableId != shooterStableId && _sink.TryResolveActor(hitStableId, out _, out _))
                {
                    _sink.ApplyDirectHit(
                        hitStableId,
                        hitPoint,
                        dir,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        def.IsAirburst,
                        def.DirectDamage * currDmgScale,
                        def.HeatTransfer * currDmgScale,
                        shooterContender,
                        shooterLabel,
                        isSpectatorShooter,
                        shooterEntityId);

                    if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
                    {
                        _sink.ApplySplashDamage(endPt, def.SplashRadius, def.SplashDamage * currDmgScale, def.HeatTransfer * currDmgScale, def.VisualClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId: hitStableId);
                    }

                    SpawnHitscanImpactChildren(def, endPt, hitNormal, dir, shooterStableId, shooterContender, shooterLabel, isSpectatorShooter, shooterPos, weaponId, currDmgScale);
                }
                else if (hitAny && hitStableId != shooterStableId)
                {
                    if (Box3DPhysicsTileSync.IsBuildingTileStableId(hitStableId))
                    {
                        _sink.ApplyBuildingImpact(hitStableId, endPt, MathF.Max(1.8f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * currDmgScale);
                    }
                    else if (Box3DPhysicsTileSync.IsTreeTileStableId(hitStableId))
                    {
                        _sink.ApplyTreeImpact(hitStableId, endPt, MathF.Max(2.5f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * currDmgScale);
                    }
                    else if (Box3DPhysicsTileSync.IsFloodlightStableId(hitStableId))
                    {
                        _sink.ApplyFloodlightImpact(hitStableId, endPt, MathF.Max(2.2f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * currDmgScale);
                    }
                    else if (Box3DPhysicsTileSync.IsCuratedPropTileStableId(hitStableId))
                    {
                        _sink.ApplyCuratedPropImpact(hitStableId, endPt, MathF.Max(1.8f, def.SplashRadius), (def.DirectDamage + def.SplashDamage) * currDmgScale);
                    }
                    else if (hitStableId == ArenaSession.StadiumFootballStableId)
                    {
                        _sink.ApplyDirectHit(
                            hitStableId,
                            hitPoint,
                            dir,
                            shooterPos,
                            def.VisualClass,
                            weaponId,
                            def.IsAirburst,
                            def.DirectDamage * currDmgScale,
                            def.HeatTransfer * currDmgScale,
                            shooterContender,
                            shooterLabel,
                            isSpectatorShooter,
                            shooterEntityId);
                    }
                    _sink.EmitNonActorHit(
                        HitTargetKind.StaticCover,
                        (int)hitStableId,
                        endPt,
                        -dir,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        def.IsAirburst,
                        isSpectatorShooter,
                        shooterEntityId);

                    SpawnHitscanImpactChildren(def, endPt, hitNormal, dir, shooterStableId, shooterContender, shooterLabel, isSpectatorShooter, shooterPos, weaponId, currDmgScale);
                }
                else if (def.IsAirburst && burstIndex == 0)
                {
                    Vector3 airPt = muzzle + dir * MathF.Min(range, MathF.Max(20f, aimDist));
                    _sink.EmitNonActorHit(
                        HitTargetKind.StaticCover,
                        -1,
                        airPt,
                        -dir,
                        shooterPos,
                        def.VisualClass,
                        weaponId,
                        isAirburst: true,
                        isSpectatorShooter,
                        shooterEntityId);
                    if (def.SplashDamage > 0f && def.SplashRadius > 0.1f)
                    {
                        _sink.ApplySplashDamage(airPt, def.SplashRadius, def.SplashDamage * currDmgScale, def.HeatTransfer * currDmgScale, def.VisualClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId: 0UL);
                    }
                }
            }

            _sink.EmitTracer(muzzle, endPt, def.ColorRgba, def.TracerTtl, def.VisualClass, weaponId, isSpectatorShooter, shooterEntityId);
        }

        private void SpawnHitscanImpactChildren(
            OrdnanceNodeDef def,
            Vector3 hitPt,
            Vector3 normal,
            Vector3 shotDir,
            ulong shooterStableId,
            ContenderState? shooterContender,
            string shooterLabel,
            bool isSpectatorShooter,
            Vector3 shooterPos,
            string weaponId,
            float scale)
        {
            if (def.Depth + 1 >= OrdnanceNodeDef.MaxAllowedDepth)
            {
                return;
            }

            for (int t = 0; t < def.Triggers.Length; t++)
            {
                var tr = def.Triggers[t];
                if (tr.Kind == OrdnanceTriggerKind.Impact &&
                    tr.Action == OrdnanceTriggerAction.Split &&
                    tr.ChildNode is not null)
                {
                    int count = Math.Clamp(tr.SplitCount, 1, OrdnanceNodeDef.MaxShotSubSpawnBudget);
                    float coneRad = Math.Clamp(tr.SplitConeDeg, 5f, 170f) * MathF.PI / 180f;
                    Vector3 bounceBase = Vector3.Normalize(Vector3.Reflect(shotDir, normal) + normal * 0.45f);
                    var rng = _sink.State.Rng;

                    for (int k = 0; k < count; k++)
                    {
                        float ang = (k / (float)count) * MathF.Tau;
                        float yawOff = MathF.Cos(ang) * coneRad * 0.65f + ((float)rng.NextDouble() - 0.5f) * 0.1f;
                        float pitchOff = MathF.Sin(ang) * coneRad * 0.35f;
                        Vector3 cDir = ApplySpread(bounceBase, yawOff, pitchOff);
                        SpawnInstance(
                            parentId: 0,
                            depth: (byte)(def.Depth + 1),
                            tr.ChildNode,
                            shooterStableId,
                            shooterContender?.Id ?? -1,
                            isSpectatorShooter,
                            shooterLabel,
                            weaponId,
                            weaponKey: null,
                            hitPt + normal * 0.25f,
                            cDir * tr.ChildNode.InitialSpeed,
                            normal,
                            shooterPos,
                            targetStableId: 0UL,
                            scale,
                            OrdnanceEventKind.Spawned,
                            createdStep: _stepCounter);
                    }
                    return;
                }
            }
        }

        private bool IsFriendlyOrdnance(
            ulong shooterStableId,
            bool shooterIsContender,
            int shooterContenderId,
            in LiveOrdnanceInstance inst)
        {
            if (inst.ShooterStableId == shooterStableId)
            {
                return true;
            }
            if (!shooterIsContender || shooterContenderId < 0)
            {
                return false;
            }
            if (!inst.IsSpectatorShooter && inst.ShooterContenderId >= 0)
            {
                return _sink.State.AreAllies(shooterContenderId, inst.ShooterContenderId);
            }
            if (_sink.TryResolveActor(inst.ShooterStableId, out bool instIsContender, out int instContenderId) &&
                instIsContender &&
                instContenderId >= 0)
            {
                return _sink.State.AreAllies(shooterContenderId, instContenderId);
            }
            return false;
        }

        private bool TryHitInterceptableOrdnance(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            ulong shooterStableId,
            out int bestSlot,
            out float bestDist,
            out Vector3 hitPt)
        {
            bestSlot = -1;
            bestDist = maxDist;
            hitPt = Vector3.Zero;
            if (ActiveCount == 0)
            {
                return false;
            }
            bool shooterIsContender = _sink.TryResolveActor(shooterStableId, out bool sIsC, out int shooterContenderId) && sIsC;

            for (int wordIdx = 0; wordIdx < 4; wordIdx++)
            {
                ulong word = wordIdx switch
                {
                    0 => _activeMask0,
                    1 => _activeMask1,
                    2 => _activeMask2,
                    _ => _activeMask3
                };
                int baseIdx = wordIdx << 6;
                while (word != 0UL)
                {
                    int i = baseIdx + BitOperations.TrailingZeroCount(word);
                    word &= word - 1UL;

                    if (!_pool[i].Active)
                    {
                        continue;
                    }
                    ref readonly var inst = ref _pool[i];
                    if (inst.Def.InterceptHp <= 0f || IsFriendlyOrdnance(shooterStableId, shooterIsContender, shooterContenderId, in inst))
                    {
                        continue;
                    }

                    float radius = inst.Def.Motion == OrdnanceMotion.LoiterOrbit ? 1.8f : 1.0f;
                    Vector3 m = origin - inst.Pos;
                    float b = Vector3.Dot(m, dir);
                    float c = Vector3.Dot(m, m) - radius * radius;
                    if (c > 0f && b > 0f)
                    {
                        continue;
                    }
                    float discr = b * b - c;
                    if (discr < 0f)
                    {
                        continue;
                    }
                    float t = MathF.Max(0f, -b - MathF.Sqrt(discr));
                    if (t <= bestDist)
                    {
                        bestDist = t;
                        bestSlot = i;
                        hitPt = origin + dir * t;
                    }
                }
            }

            return bestSlot >= 0;
        }

        private int SpawnInstance(
            int parentId,
            byte depth,
            OrdnanceNodeDef def,
            ulong shooterStableId,
            int shooterContenderId,
            bool isSpectatorShooter,
            string shooterLabel,
            string weaponId,
            ProceduralWeaponKey? weaponKey,
            Vector3 pos,
            Vector3 vel,
            Vector3 normal,
            Vector3 shooterOriginPos,
            ulong targetStableId,
            float damageScale,
            OrdnanceEventKind emitKind,
            int createdStep)
        {
            if (depth >= OrdnanceNodeDef.MaxAllowedDepth)
            {
                return -1;
            }

            int slot = FindFreeSlot();
            if (slot < 0)
            {
                slot = EvictLowestPrioritySlot();
            }

            int id = _nextOrdnanceId++;
            if (depth > MaxObservedDepth)
            {
                MaxObservedDepth = depth;
            }

            _pool[slot] = new LiveOrdnanceInstance
            {
                Active = true,
                OrdnanceId = id,
                ParentOrdnanceId = parentId,
                ShooterStableId = shooterStableId,
                ShooterContenderId = shooterContenderId,
                IsSpectatorShooter = isSpectatorShooter,
                ShooterLabel = shooterLabel,
                WeaponId = weaponId,
                WeaponKey = weaponKey,
                Def = def,
                Depth = depth,
                Pos = pos,
                PrevPos = pos,
                Vel = vel,
                SurfaceNormal = normal,
                AnchorPos = pos,
                ShooterOriginPos = shooterOriginPos,
                TargetStableId = targetStableId,
                Age = 0f,
                StageAge = 0f,
                WhileAliveTimer = def.WhileAlive is { } wa ? MathF.Max(0f, wa.Interval - 0.1f) : 0f,
                WhileAliveCount = 0,
                OrbitAngle = 0f,
                Hp = def.InterceptHp,
                Armed = def.ArmDelay <= 0f,
                EjectSabotVfx = false,
                PenetrationsUsed = 0,
                LastPenetratedStableId = 0,
                DamageScale = damageScale,
                CreatedStep = createdStep
            };

            SetActiveBit(slot);
            ActiveCount++;
            if (emitKind == OrdnanceEventKind.StageTransition &&
                def.Motion == OrdnanceMotion.HomingMissile &&
                _pool[slot].TargetStableId == 0UL)
            {
                Vector3 seekDir = vel.LengthSquared() > 1e-4f ? Vector3.Normalize(vel) : Vector3.UnitZ;
                TryResolveHomingTarget(ref _pool[slot], seekDir, out _);
            }
            EmitNetEvent(in _pool[slot], emitKind);
            return slot;
        }

        private int FindFreeSlot()
        {
            ulong free0 = ~_activeMask0;
            if (free0 != 0UL) return BitOperations.TrailingZeroCount(free0);
            ulong free1 = ~_activeMask1;
            if (free1 != 0UL) return 64 + BitOperations.TrailingZeroCount(free1);
            ulong free2 = ~_activeMask2;
            if (free2 != 0UL) return 128 + BitOperations.TrailingZeroCount(free2);
            ulong free3 = ~_activeMask3;
            if (free3 != 0UL) return 192 + BitOperations.TrailingZeroCount(free3);
            return -1;
        }

        private int EvictLowestPrioritySlot()
        {
            int bestIdx = 0;
            int lowestTier = int.MaxValue;
            float oldestAge = -1f;

            for (int i = 0; i < PoolCapacity; i++)
            {
                ref readonly var inst = ref _pool[i];
                if (!inst.Active)
                {
                    return i;
                }

                int tier = inst.Def.Motion switch
                {
                    OrdnanceMotion.StationaryMine => 0,
                    OrdnanceMotion.Ballistic when inst.Depth > 0 => 1,
                    OrdnanceMotion.Ballistic or OrdnanceMotion.RocketBoosted => 2,
                    OrdnanceMotion.HomingMissile => 3,
                    OrdnanceMotion.LoiterOrbit => 4,
                    _ => 0
                };

                if (tier < lowestTier || (tier == lowestTier && inst.Age > oldestAge))
                {
                    lowestTier = tier;
                    oldestAge = inst.Age;
                    bestIdx = i;
                }
            }

            EmitNetEvent(in _pool[bestIdx], OrdnanceEventKind.Expired);
            FreeSlot(bestIdx);
            return bestIdx;
        }

        private void FreeSlot(int slotIndex)
        {
            if (_pool[slotIndex].Active)
            {
                _pool[slotIndex] = default;
                ClearActiveBit(slotIndex);
                ActiveCount--;
            }
        }

        private void EmitNetEvent(in LiveOrdnanceInstance inst, OrdnanceEventKind kind)
        {
            int shooterEntityId = inst.IsSpectatorShooter
                ? (int)(inst.ShooterStableId - 3000UL)
                : inst.ShooterContenderId;

            int targetEntityId = -1;
            bool targetIsSpec = false;
            if (inst.TargetStableId >= 3000UL)
            {
                targetIsSpec = true;
                targetEntityId = (int)(inst.TargetStableId - 3000UL);
            }
            else if (inst.TargetStableId >= ArenaSession.ContenderStableIdBase)
            {
                targetEntityId = (int)(inst.TargetStableId - ArenaSession.ContenderStableIdBase);
            }

            _netEvents.Add(new OrdnanceNetEvent(
                inst.OrdnanceId,
                inst.ParentOrdnanceId,
                (byte)kind == (byte)OrdnanceEventKind.Spawned ? OrdnanceEventKind.Spawned : kind,
                inst.ShooterStableId,
                inst.IsSpectatorShooter,
                shooterEntityId,
                inst.WeaponKey,
                inst.Def.DefIndex,
                inst.Pos,
                inst.Vel,
                targetEntityId,
                targetIsSpec,
                _sink.State.Time,
                (byte)inst.Def.VisualShape,
                inst.Def.ColorRgba));
        }

        private static Vector3 ApplyPitchBias(Vector3 dir, float pitchDeg)
        {
            if (MathF.Abs(pitchDeg) < 0.01f)
            {
                return dir;
            }
            Vector3 right = Vector3.Cross(dir, Vector3.UnitY);
            if (right.LengthSquared() < 1e-5f)
            {
                right = Vector3.UnitX;
            }
            else
            {
                right = Vector3.Normalize(right);
            }
            // Cross(dir, UnitY) with positive angle pitches upward (+Y)
            float rad = pitchDeg * MathF.PI / 180f;
            var q = Quaternion.CreateFromAxisAngle(right, rad);
            Vector3 pitched = Vector3.Transform(dir, q);
            return pitched.LengthSquared() > 1e-6f ? Vector3.Normalize(pitched) : Vector3.UnitY;
        }

        private static Vector3 ApplySpread(Vector3 baseDir, float yawOffset, float pitchOffset)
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

        private static Vector3 RotateTowards(Vector3 current, Vector3 target, float maxRadians)
        {
            float dot = Math.Clamp(Vector3.Dot(current, target), -1f, 1f);
            float angle = MathF.Acos(dot);
            if (angle <= maxRadians || angle < 1e-4f)
            {
                return target;
            }
            float t = maxRadians / angle;
            Vector3 lerped = Vector3.Lerp(current, target, t);
            return lerped.LengthSquared() > 1e-6f ? Vector3.Normalize(lerped) : target;
        }
    }
}
