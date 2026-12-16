using System;
using System.Numerics;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public enum CornerPeekPhase
    {
        Inactive = 0,
        HoldCover = 1,
        StepOutPeek = 2,
        FireWindow = 3,
        RetreatCover = 4
    }

    public readonly record struct CornerPeekCommand(
        bool IsActive,
        CornerPeekPhase Phase,
        float GoalX,
        float GoalZ,
        bool SlowApproach,
        bool AllowReverseStep,
        bool SuppressFire);

    /// <summary>
    /// Allocation-free cadence-synced corner-peek state machine
    /// (HoldCover -> StepOutPeek -> FireWindow -> RetreatCover) keyed off primary weapon
    /// reload period, remaining cooldown, thermal headroom, and step-out travel lead time.
    /// </summary>
    public struct BotCornerPeekController
    {
        private const float EdgeRefreshIntervalSec = 0.45f;
        private const float GhostMaxAgeSec = 4.5f;
        private const float FireWindowTimeoutBackoffSec = 0.65f;

        private CornerPeekPhase _phase;
        private float _phaseTimer;
        private float _edgeCacheTimer;
        private int _cachedTargetId;
        private bool _hasEdge;
        private CornerPeekEdge _edge;
        private float _lastPrimaryCooldown;
        private float _fireWindowTimer;
        private float _stepOutBackoffTimer;

        public CornerPeekPhase CurrentPhase => _phase;
        public bool HasActiveEdge => _hasEdge;
        public CornerPeekEdge ActiveEdge => _edge;
        public int CachedTargetId => _cachedTargetId;

        public void Reset()
        {
            _phase = CornerPeekPhase.Inactive;
            _phaseTimer = 0f;
            _edgeCacheTimer = 0f;
            _cachedTargetId = -1;
            _hasEdge = false;
            _edge = default;
            _lastPrimaryCooldown = 0f;
            _fireWindowTimer = 0f;
            _stepOutBackoffTimer = 0f;
        }

        public CornerPeekCommand Step(
            in BotObservation obs,
            in WeaponLoadoutProfile loadout,
            in WeaponFirePlan firePlan,
            bool hasTarget,
            in BotVisibleContender target,
            bool targetHasLos,
            float preferredRange,
            float ringMarginBuffer = 16f,
            bool suppressPeekOut = false)
        {
            if (obs.Self.Chassis.IsVtol || !loadout.PrefersCornerPeek)
            {
                Reset();
                return default;
            }

            int effTargetId;
            Vector3 effAimPos;
            bool effHasLos;
            if (hasTarget)
            {
                effTargetId = target.SlotId;
                effAimPos = target.AimPosition;
                effHasLos = targetHasLos;
            }
            else if (_hasEdge &&
                     BotTacticalQueries.TryFindCornerPeekGhostTarget(
                         in obs,
                         _cachedTargetId,
                         GhostMaxAgeSec,
                         out int ghostId,
                         out Vector3 ghostAim))
            {
                effTargetId = ghostId;
                effAimPos = ghostAim;
                effHasLos = false;
            }
            else
            {
                Reset();
                return default;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float toEffDx = effAimPos.X - selfX;
            float toEffDz = effAimPos.Z - selfZ;
            float effDist = MathF.Sqrt(toEffDx * toEffDx + toEffDz * toEffDz);
            float minStandoff = loadout.PrimaryArchetype == BotWeaponArchetype.Sniper
                ? MathF.Max(85f, preferredRange * 0.48f)
                : 12f;
            float minActiveStandoff = _hasEdge ? minStandoff * 0.90f : minStandoff;
            if (effDist < minActiveStandoff)
            {
                Reset();
                _lastPrimaryCooldown = loadout.PrimaryRemainingCooldownSec;
                return default;
            }

            float dt = MathF.Max(0f, obs.Match.Dt);
            _phaseTimer += dt;
            if (_edgeCacheTimer > 0f)
            {
                _edgeCacheTimer = MathF.Max(0f, _edgeCacheTimer - dt);
            }
            if (_stepOutBackoffTimer > 0f)
            {
                _stepOutBackoffTimer = MathF.Max(0f, _stepOutBackoffTimer - dt);
            }

            bool targetChanged = _cachedTargetId != effTargetId;
            if (targetChanged)
            {
                _cachedTargetId = effTargetId;
                _hasEdge = false;
                _edgeCacheTimer = 0f;
                _phase = CornerPeekPhase.Inactive;
                _phaseTimer = 0f;
                _fireWindowTimer = 0f;
                _stepOutBackoffTimer = 0f;
            }

            bool allowEdgeRefresh = !_hasEdge ||
                                    (_edgeCacheTimer <= 0f && _phase is CornerPeekPhase.Inactive or CornerPeekPhase.HoldCover);
            if (allowEdgeRefresh)
            {
                _edgeCacheTimer = EdgeRefreshIntervalSec;
                if (BotTacticalQueries.TryFindCornerPeekEdge(
                        in obs,
                        effAimPos,
                        preferredRange,
                        out CornerPeekEdge found,
                        ringMarginBuffer,
                        minStandoff))
                {
                    float hx = found.HoldX;
                    float hz = found.HoldZ;
                    float px = found.PeekX;
                    float pz = found.PeekZ;
                    RingRisk.ClampDriftGoal(in obs, ref hx, ref hz);
                    RingRisk.ClampDriftGoal(in obs, ref px, ref pz);
                    _edge = found with { HoldX = hx, HoldZ = hz, PeekX = px, PeekZ = pz };
                    _hasEdge = true;
                }
                else
                {
                    Reset();
                    _lastPrimaryCooldown = loadout.PrimaryRemainingCooldownSec;
                    return default;
                }
            }

            float distHoldSq = (_edge.HoldX - selfX) * (_edge.HoldX - selfX) + (_edge.HoldZ - selfZ) * (_edge.HoldZ - selfZ);
            float distPeekSq = (_edge.PeekX - selfX) * (_edge.PeekX - selfX) + (_edge.PeekZ - selfZ) * (_edge.PeekZ - selfZ);
            if (MathF.Min(distHoldSq, distPeekSq) > 48f * 48f)
            {
                Reset();
                _lastPrimaryCooldown = loadout.PrimaryRemainingCooldownSec;
                return default;
            }

            float curCd = MathF.Max(0f, loadout.PrimaryRemainingCooldownSec);
            float reloadPeriod = MathF.Max(0.20f, loadout.PrimaryReloadPeriodSec);
            bool shotFired = curCd > _lastPrimaryCooldown + 0.08f ||
                             (curCd >= reloadPeriod * 0.72f && _lastPrimaryCooldown < reloadPeriod * 0.35f);

            float maxSpeed = MathF.Max(8f, obs.Self.Chassis.MaxSpeed);
            float estTravelSec = _edge.StepOutDistM / (maxSpeed * 0.72f);
            float stepOutLeadSec = Math.Clamp(estTravelSec + 0.12f, 0.18f, MathF.Min(0.45f, reloadPeriod * 0.65f));

            if (_phase == CornerPeekPhase.Inactive)
            {
                if (suppressPeekOut)
                {
                    _phase = (effHasLos || shotFired || firePlan.AllUsableWeaponsHot)
                        ? CornerPeekPhase.RetreatCover
                        : CornerPeekPhase.HoldCover;
                    _phaseTimer = 0f;
                }
                else if (shotFired || firePlan.AllUsableWeaponsHot)
                {
                    _phase = CornerPeekPhase.RetreatCover;
                    _phaseTimer = 0f;
                }
                else if (curCd > stepOutLeadSec || _stepOutBackoffTimer > 0f)
                {
                    _phase = CornerPeekPhase.HoldCover;
                    _phaseTimer = 0f;
                }
                else if (effHasLos && curCd <= 0.03f)
                {
                    _phase = CornerPeekPhase.FireWindow;
                    _phaseTimer = 0f;
                    _fireWindowTimer = 0f;
                }
                else
                {
                    _phase = CornerPeekPhase.StepOutPeek;
                    _phaseTimer = 0f;
                }
            }

            switch (_phase)
            {
                case CornerPeekPhase.HoldCover:
                {
                    if (shotFired)
                    {
                        _phase = CornerPeekPhase.RetreatCover;
                        _phaseTimer = 0f;
                    }
                    else if (!suppressPeekOut &&
                             !firePlan.AllUsableWeaponsHot &&
                             curCd <= stepOutLeadSec &&
                             _stepOutBackoffTimer <= 0f)
                    {
                        _phase = CornerPeekPhase.StepOutPeek;
                        _phaseTimer = 0f;
                    }
                    break;
                }

                case CornerPeekPhase.StepOutPeek:
                {
                    if (suppressPeekOut || shotFired || firePlan.AllUsableWeaponsHot)
                    {
                        _phase = CornerPeekPhase.RetreatCover;
                        _phaseTimer = 0f;
                    }
                    else if (effHasLos && curCd <= 0.03f)
                    {
                        _phase = CornerPeekPhase.FireWindow;
                        _phaseTimer = 0f;
                        _fireWindowTimer = 0f;
                    }
                    else if (_phaseTimer >= 1.65f)
                    {
                        _phase = CornerPeekPhase.HoldCover;
                        _phaseTimer = 0f;
                        _edgeCacheTimer = 0f;
                        _stepOutBackoffTimer = 0.45f;
                    }
                    break;
                }

                case CornerPeekPhase.FireWindow:
                {
                    _fireWindowTimer += dt;
                    if (suppressPeekOut || shotFired || firePlan.AllUsableWeaponsHot)
                    {
                        _phase = CornerPeekPhase.RetreatCover;
                        _phaseTimer = 0f;
                    }
                    else if ((!effHasLos && _fireWindowTimer > 0.25f) || _fireWindowTimer >= 0.85f)
                    {
                        _phase = CornerPeekPhase.HoldCover;
                        _phaseTimer = 0f;
                        _stepOutBackoffTimer = FireWindowTimeoutBackoffSec;
                        if (!effHasLos)
                        {
                            _edgeCacheTimer = 0f;
                        }
                    }
                    break;
                }

                case CornerPeekPhase.RetreatCover:
                {
                    bool tuckedInHold = (!effHasLos && _phaseTimer >= 0.16f) ||
                                        distHoldSq <= 2.4f * 2.4f ||
                                        _phaseTimer >= 0.55f;
                    if (tuckedInHold)
                    {
                        _phase = CornerPeekPhase.HoldCover;
                        _phaseTimer = 0f;
                    }
                    break;
                }
            }

            _lastPrimaryCooldown = curCd;

            return _phase switch
            {
                CornerPeekPhase.HoldCover => new CornerPeekCommand(
                    IsActive: true,
                    Phase: CornerPeekPhase.HoldCover,
                    GoalX: _edge.HoldX,
                    GoalZ: _edge.HoldZ,
                    SlowApproach: true,
                    AllowReverseStep: true,
                    SuppressFire: true),

                CornerPeekPhase.StepOutPeek => new CornerPeekCommand(
                    IsActive: true,
                    Phase: CornerPeekPhase.StepOutPeek,
                    GoalX: _edge.PeekX,
                    GoalZ: _edge.PeekZ,
                    SlowApproach: distPeekSq <= 3.2f * 3.2f,
                    AllowReverseStep: false,
                    SuppressFire: curCd > 0.03f || !effHasLos || firePlan.AllUsableWeaponsHot),

                CornerPeekPhase.FireWindow => new CornerPeekCommand(
                    IsActive: true,
                    Phase: CornerPeekPhase.FireWindow,
                    GoalX: _edge.PeekX,
                    GoalZ: _edge.PeekZ,
                    SlowApproach: true,
                    AllowReverseStep: false,
                    SuppressFire: firePlan.AllUsableWeaponsHot),

                CornerPeekPhase.RetreatCover => new CornerPeekCommand(
                    IsActive: true,
                    Phase: CornerPeekPhase.RetreatCover,
                    GoalX: _edge.HoldX,
                    GoalZ: _edge.HoldZ,
                    SlowApproach: false,
                    AllowReverseStep: true,
                    SuppressFire: true),

                _ => default
            };
        }
    }
}
