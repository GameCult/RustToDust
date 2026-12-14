using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;

namespace RustToDust.Client;

public enum KillShotCamState
{
    Idle = 0,
    Active = 1
}

public enum KillShotCamMode
{
    None = 0,
    SoloDilated = 1,
    MultiplayerRealTime = 2
}

public enum KillShotCamCancelReason
{
    None = 0,
    Completed = 1,
    Danger = 2,
    PlayerInput = 3,
    MenuOrPause = 4,
    MatchReset = 5,
    Disabled = 6,
    TargetInvalid = 7
}

public enum KillCamTargetKind
{
    None = 0,
    Contender = 1,
    Spectator = 2
}

public enum KillCamInputKind
{
    KeyOrButton = 0,
    MouseMotion = 1
}

/// <summary>
/// Pure .NET state machine, danger-gating evaluator, and unscaled wall-clock timeline controller
/// for the slow-motion Kill-Shot Cam (Cut 15c).
/// <para>
/// Invariants:
/// <list type="bullet">
/// <item>Never dilates time in multiplayer (<see cref="NetworkMode.ListenHost"/> or <see cref="NetworkMode.RemoteClient"/>): <see cref="TargetTimeScale"/> is strictly <c>1.0</c>.</item>
/// <item>Measures orbit duration on unscaled real wall-clock time (<c>realDt</c>), never scaled simulation time.</item>
/// <item>Never activates or stays active when <see cref="IsOutOfDanger"/> fails.</item>
/// </list>
/// </para>
/// </summary>
public sealed class KillShotCamController
{
    public const float CooldownRealSec = 5.5f;
    public const float SoloDurationRealSec = 1.90f;
    public const float SoloEaseInRealSec = 0.10f;
    public const float SoloHoldEndRealSec = 1.62f;
    public const float SoloEaseOutRealSec = 0.28f;
    public const float SoloMinTimeScale = 0.18f;
    public const float MultiplayerDurationRealSec = 1.65f;

    public const float SafeRingMarginMeters = 12.0f;
    public const float RecentHitGraceRealSec = 1.50f;
    public const float HostileUnseenDangerMeters = 65.0f;
    public const float HostileVisibleDangerMeters = 140.0f;

    public const float SoloMouseGraceRealSec = 0.25f;
    public const float MouseCancelThresholdPx = 4.0f;
    public const float MaxWreckTrackStepMeters = 25.0f;

    public const float InitialAzimuthOffsetDeg = 38.0f;
    public const float SweepAzimuthDeg = 32.0f;
    public const float HeroicPitchDeg = -12.0f;
    public const float InitialFovOffsetDeg = -8.0f;
    public const float MinOrbitDistanceMeters = 7.5f;
    public const float MaxOrbitDistanceMeters = 11.5f;

    private float _lastLocalHitRealSec = float.NegativeInfinity;
    private float _lastKillCamEndRealSec = float.NegativeInfinity;
    private float _elapsedRealSec;
    private float _durationRealSec;
    private float _startAzimuthRad;
    private float _sweepSign = 1.0f;
    private readonly CameraDroneRenderSample[] _droneSampleBuf = new CameraDroneRenderSample[CameraDroneSwarm.MaxCapacity];

    public KillShotCamState State { get; private set; } = KillShotCamState.Idle;
    public KillShotCamMode Mode { get; private set; } = KillShotCamMode.None;
    public bool IsActive => State == KillShotCamState.Active;
    public KillShotCamCancelReason LastCancelReason { get; private set; } = KillShotCamCancelReason.None;
    public int ActivationCount { get; private set; }

    public KillCamTargetKind TargetKind { get; private set; } = KillCamTargetKind.None;
    public int TargetId { get; private set; } = -1;

    public double TargetTimeScale { get; private set; } = 1.0;
    public float OrbitAzimuthRad { get; private set; }
    public float OrbitPitchRad { get; private set; }
    public float OrbitDistanceMeters { get; private set; } = 9.0f;
    public float FovOffsetDeg { get; private set; }
    public Vector3 AnchorPos { get; private set; }
    public float ElapsedRealSec => _elapsedRealSec;
    public float DurationRealSec => _durationRealSec;

    public bool IsUsingDroneFeed { get; private set; }
    public ushort ActiveDroneId { get; private set; }
    public CameraDroneShotKind ActiveShotKind { get; private set; } = CameraDroneShotKind.SlowHeroOrbit;
    public Vector3 ActiveCamPos { get; private set; }
    public Vector3 ActiveLookTarget { get; private set; }
    public float ActiveFovDeg { get; private set; } = CameraDroneSwarm.DefaultCameraFovDeg;

    public void Reset()
    {
        State = KillShotCamState.Idle;
        Mode = KillShotCamMode.None;
        LastCancelReason = KillShotCamCancelReason.None;
        TargetKind = KillCamTargetKind.None;
        TargetId = -1;
        TargetTimeScale = 1.0;
        OrbitAzimuthRad = 0f;
        OrbitPitchRad = 0f;
        OrbitDistanceMeters = 9.0f;
        FovOffsetDeg = 0f;
        AnchorPos = Vector3.Zero;
        _elapsedRealSec = 0f;
        _durationRealSec = 0f;
        _startAzimuthRad = 0f;
        _sweepSign = 1.0f;
        _lastLocalHitRealSec = float.NegativeInfinity;
        _lastKillCamEndRealSec = float.NegativeInfinity;
        ClearDroneFeed();
    }

    public bool Cancel(KillShotCamCancelReason reason, float realTimeSec = 0f)
    {
        if (!IsActive)
        {
            TargetTimeScale = 1.0;
            FovOffsetDeg = 0f;
            ClearDroneFeed();
            return false;
        }

        State = KillShotCamState.Idle;
        Mode = KillShotCamMode.None;
        LastCancelReason = reason;
        TargetKind = KillCamTargetKind.None;
        TargetId = -1;
        TargetTimeScale = 1.0;
        OrbitPitchRad = 0f;
        FovOffsetDeg = 0f;
        _elapsedRealSec = 0f;
        _durationRealSec = 0f;
        ClearDroneFeed();
        if (float.IsFinite(realTimeSec) && realTimeSec > _lastKillCamEndRealSec)
        {
            _lastKillCamEndRealSec = realTimeSec;
        }
        return true;
    }

    private void ClearDroneFeed()
    {
        IsUsingDroneFeed = false;
        ActiveDroneId = 0;
        ActiveShotKind = CameraDroneShotKind.SlowHeroOrbit;
        ActiveCamPos = Vector3.Zero;
        ActiveLookTarget = Vector3.Zero;
        ActiveFovDeg = CameraDroneSwarm.DefaultCameraFovDeg;
    }

    public bool NotifyPlayerInput(KillCamInputKind inputKind, float mouseDeltaPx = 0f, float realTimeSec = 0f)
    {
        if (!IsActive)
        {
            return false;
        }

        if (inputKind == KillCamInputKind.KeyOrButton)
        {
            return Cancel(KillShotCamCancelReason.PlayerInput, realTimeSec);
        }

        if (!float.IsFinite(mouseDeltaPx) || mouseDeltaPx <= MouseCancelThresholdPx)
        {
            return false;
        }

        if (Mode == KillShotCamMode.MultiplayerRealTime || _elapsedRealSec >= SoloMouseGraceRealSec)
        {
            return Cancel(KillShotCamCancelReason.PlayerInput, realTimeSec);
        }

        return false;
    }

    public void ConsumeEvents(
        IReadOnlyList<ISimEvent> events,
        IClientArenaSession? session,
        float realTimeSec,
        bool enabled,
        Func<Vector3, Vector3, float, float>? rayClearance = null)
    {
        if (events is null || events.Count == 0 || session is null)
        {
            return;
        }

        int localId = session.LocalContenderId;
        bool resetSeen = false;
        bool hitTakenThisBatch = false;
        int? killedContenderId = null;
        int? killedPatronId = null;

        for (int i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case MatchResetEvent:
                    resetSeen = true;
                    break;

                case HitImpactEvent hit:
                    if (hit.TargetKind == (byte)HitTargetKind.Contender &&
                        hit.TargetId == localId &&
                        (hit.ArmorDamage + hit.CoreDamage) > 0f)
                    {
                        _lastLocalHitRealSec = realTimeSec;
                        hitTakenThisBatch = true;
                    }
                    break;

                case ContenderEliminatedEvent elim:
                    if (!elim.IsSpectatorKiller &&
                        elim.KillerId == localId &&
                        elim.VictimId != localId &&
                        !session.ViewState.AreAllies(localId, elim.VictimId))
                    {
                        killedContenderId ??= elim.VictimId;
                    }
                    break;

                case SpectatorDestroyedEvent sdet:
                    if (sdet.KillerContenderId == localId &&
                        IsPatronSpectator(session.ViewState, sdet.SpectatorId))
                    {
                        killedPatronId ??= sdet.SpectatorId;
                    }
                    break;
            }
        }

        if (resetSeen)
        {
            bool wasActive = IsActive;
            Reset();
            if (wasActive)
            {
                LastCancelReason = KillShotCamCancelReason.MatchReset;
            }
            return;
        }

        if (!enabled)
        {
            if (IsActive)
            {
                Cancel(KillShotCamCancelReason.Disabled, realTimeSec);
            }
            return;
        }

        if (hitTakenThisBatch && IsActive)
        {
            Cancel(KillShotCamCancelReason.Danger, realTimeSec);
            return;
        }

        if (IsActive)
        {
            return;
        }

        if (killedContenderId.HasValue)
        {
            EvaluateTrigger(
                session,
                realTimeSec,
                enabled,
                KillCamTargetKind.Contender,
                killedContenderId.Value,
                rayClearance);
        }
        else if (killedPatronId.HasValue)
        {
            EvaluateTrigger(
                session,
                realTimeSec,
                enabled,
                KillCamTargetKind.Spectator,
                killedPatronId.Value,
                rayClearance);
        }
    }

    public bool EvaluateTrigger(
        IClientArenaSession session,
        float realTimeSec,
        bool enabled,
        KillCamTargetKind targetKind,
        int targetId,
        Func<Vector3, Vector3, float, float>? rayClearance = null)
    {
        if (!enabled || IsActive || targetKind == KillCamTargetKind.None)
        {
            return false;
        }

        if ((realTimeSec - _lastKillCamEndRealSec) < CooldownRealSec)
        {
            return false;
        }

        int? ignoreContenderId = targetKind == KillCamTargetKind.Contender ? targetId : null;
        int? ignoreSpectatorId = targetKind == KillCamTargetKind.Spectator ? targetId : null;
        if (!IsOutOfDanger(session, realTimeSec, ignoreContenderId, ignoreSpectatorId))
        {
            return false;
        }

        if (!TryResolveTargetPose(session, targetKind, targetId, alpha: 1f, out Vector3 pivot, out float orbitDist))
        {
            return false;
        }

        var local = session.LocalContender;
        float dx = pivot.X - local.X;
        float dz = pivot.Z - local.Z;
        float sightYaw = (dx * dx + dz * dz) > 1e-4f
            ? MathF.Atan2(dx, dz)
            : local.Yaw;

        float offsetRad = InitialAzimuthOffsetDeg * (MathF.PI / 180f);
        float sideSign = 1.0f;
        if (rayClearance is not null)
        {
            float pitchRad = HeroicPitchDeg * (MathF.PI / 180f);
            float cosP = MathF.Cos(pitchRad);
            float sinP = MathF.Sin(pitchRad);

            float azPlus = sightYaw + offsetRad;
            Vector3 backPlus = new(-MathF.Sin(azPlus) * cosP, sinP, -MathF.Cos(azPlus) * cosP);
            float clearPlus = rayClearance(pivot, Vector3.Normalize(backPlus), orbitDist);

            float azMinus = sightYaw - offsetRad;
            Vector3 backMinus = new(-MathF.Sin(azMinus) * cosP, sinP, -MathF.Cos(azMinus) * cosP);
            float clearMinus = rayClearance(pivot, Vector3.Normalize(backMinus), orbitDist);

            sideSign = clearMinus > clearPlus + 0.25f ? -1.0f : 1.0f;
        }

        bool isSolo = session.ConnectionStatus.Mode == NetworkMode.Solo;
        State = KillShotCamState.Active;
        Mode = isSolo ? KillShotCamMode.SoloDilated : KillShotCamMode.MultiplayerRealTime;
        LastCancelReason = KillShotCamCancelReason.None;
        TargetKind = targetKind;
        TargetId = targetId;
        ActivationCount++;

        _elapsedRealSec = 0f;
        _durationRealSec = isSolo ? SoloDurationRealSec : MultiplayerDurationRealSec;
        _sweepSign = sideSign;
        _startAzimuthRad = sightYaw + sideSign * offsetRad;

        AnchorPos = pivot;
        OrbitDistanceMeters = orbitDist;
        OrbitAzimuthRad = _startAzimuthRad;
        OrbitPitchRad = HeroicPitchDeg * (MathF.PI / 180f);
        FovOffsetDeg = InitialFovOffsetDeg;
        TargetTimeScale = 1.0;

        int cap = Math.Clamp(session.CameraDroneCapacity, 0, _droneSampleBuf.Length);
        int count = cap > 0 ? session.SampleInterpolatedCameraDrones(1f, _droneSampleBuf.AsSpan(0, cap)) : 0;
        if (count > 0 && CameraDroneSwarm.TrySelectBestKillCamDrone(
            _droneSampleBuf.AsSpan(0, count),
            pivot,
            out CameraDroneRenderSample bestDrone,
            maxRangeMeters: 120f,
            rayClearance: rayClearance))
        {
            IsUsingDroneFeed = true;
            ActiveDroneId = bestDrone.DroneId;
            ActiveShotKind = bestDrone.ShotKind;
            ActiveCamPos = bestDrone.Pos;
            ActiveLookTarget = ResolveDroneKillLookTarget(in bestDrone, pivot);
            ActiveFovDeg = bestDrone.FovDeg > 1f ? bestDrone.FovDeg : CameraDroneSwarm.DefaultCameraFovDeg;
        }
        else
        {
            ClearDroneFeed();
        }
        return true;
    }

    public bool IsOutOfDanger(
        IClientArenaSession session,
        float realTimeSec,
        int? ignoreContenderId = null,
        int? ignoreSpectatorId = null)
    {
        if (session is null)
        {
            return false;
        }

        var state = session.ViewState;
        var local = session.LocalContender;
        int localId = session.LocalContenderId;

        // 1. Local contender alive, active on ground, not waiting for respawn, not in drop pod
        if (!local.Alive || local.WaitingForRespawn || local.IsInDropPod)
        {
            return false;
        }

        // 2. Inside safe ring margin (SafeRadius - 12m)
        if (state.Spectators.SignedOutsideDistance(local.X, local.Z) > -SafeRingMarginMeters)
        {
            return false;
        }

        // 3. No recent damaging hit taken within 1.50s
        if ((realTimeSec - _lastLocalHitRealSec) < RecentHitGraceRealSec)
        {
            return false;
        }

        // 4. No other alive non-allied contender within 65m OR (<= 140m && visible)
        float unseenSq = HostileUnseenDangerMeters * HostileUnseenDangerMeters;
        float visibleSq = HostileVisibleDangerMeters * HostileVisibleDangerMeters;
        for (int i = 0; i < state.Contenders.Count; i++)
        {
            var c = state.Contenders[i];
            if (c.Id == localId || (ignoreContenderId.HasValue && c.Id == ignoreContenderId.Value))
            {
                continue;
            }
            if (!c.Alive || c.WaitingForRespawn || c.IsInDropPod || state.AreAllies(localId, c.Id))
            {
                continue;
            }

            float dx = c.X - local.X;
            float dy = c.Y - local.Y;
            float dz = c.Z - local.Z;
            float distSq = dx * dx + dy * dy + dz * dz;
            if (distSq <= unseenSq)
            {
                return false;
            }
            if (distSq <= visibleSq && session.IsContenderVisible(c.Id))
            {
                return false;
            }
        }

        // 5. No alive non-neutral spectator targeting local contender
        var specs = state.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            if (ignoreSpectatorId.HasValue && s.Id == ignoreSpectatorId.Value)
            {
                continue;
            }
            if (s.Alive && s.Stance != SpectatorStance.Neutral && s.TargetContenderId == localId)
            {
                return false;
            }
        }

        return true;
    }

    public void Step(float realDt, IClientArenaSession? session, float realTimeSec, float alpha = 1f)
    {
        if (!IsActive)
        {
            TargetTimeScale = 1.0;
            FovOffsetDeg = 0f;
            return;
        }

        if (session is null)
        {
            Cancel(KillShotCamCancelReason.TargetInvalid, realTimeSec);
            return;
        }

        // Enforce network mode invariant continuously (MP NEVER dilates time)
        if (session.ConnectionStatus.Mode != NetworkMode.Solo && Mode == KillShotCamMode.SoloDilated)
        {
            Mode = KillShotCamMode.MultiplayerRealTime;
            _durationRealSec = MathF.Min(_durationRealSec, MultiplayerDurationRealSec);
            TargetTimeScale = 1.0;
        }

        int? ignoreContenderId = TargetKind == KillCamTargetKind.Contender ? TargetId : null;
        int? ignoreSpectatorId = TargetKind == KillCamTargetKind.Spectator ? TargetId : null;
        if (!IsOutOfDanger(session, realTimeSec, ignoreContenderId, ignoreSpectatorId))
        {
            Cancel(KillShotCamCancelReason.Danger, realTimeSec);
            return;
        }

        if (TryResolveTargetPose(session, TargetKind, TargetId, alpha, requireDead: true, out Vector3 pivot, out float orbitDist))
        {
            float maxStepSq = MaxWreckTrackStepMeters * MaxWreckTrackStepMeters;
            if ((pivot - AnchorPos).LengthSquared() <= maxStepSq)
            {
                AnchorPos = pivot;
                OrbitDistanceMeters = orbitDist;
            }
        }
        else if (!TargetExists(session, TargetKind, TargetId))
        {
            Cancel(KillShotCamCancelReason.TargetInvalid, realTimeSec);
            return;
        }

        float dt = float.IsFinite(realDt) && realDt > 0f ? MathF.Min(realDt, 0.25f) : 0f;
        _elapsedRealSec += dt;

        if (_elapsedRealSec >= _durationRealSec)
        {
            Cancel(KillShotCamCancelReason.Completed, realTimeSec);
            return;
        }

        float u = Math.Clamp(_elapsedRealSec / MathF.Max(1e-4f, _durationRealSec), 0f, 1f);
        float sweepRad = SweepAzimuthDeg * (MathF.PI / 180f);
        float smoothU = u * u * (3f - 2f * u);
        OrbitAzimuthRad = _startAzimuthRad + _sweepSign * sweepRad * smoothU;
        OrbitPitchRad = HeroicPitchDeg * (MathF.PI / 180f);
        FovOffsetDeg = InitialFovOffsetDeg * (1f - u) * (1f - u);

        TargetTimeScale = Mode == KillShotCamMode.SoloDilated
            ? EvaluateSoloTimeScale(_elapsedRealSec)
            : 1.0;

        if (IsUsingDroneFeed)
        {
            int cap = Math.Clamp(session.CameraDroneCapacity, 0, _droneSampleBuf.Length);
            int count = cap > 0 ? session.SampleInterpolatedCameraDrones(alpha, _droneSampleBuf.AsSpan(0, cap)) : 0;
            bool foundLive = false;
            for (int i = 0; i < count; i++)
            {
                ref readonly var s = ref _droneSampleBuf[i];
                if (s.DroneId == ActiveDroneId &&
                    s.Lifecycle != CameraDroneLifecycle.DestroyedPause &&
                    s.Lifecycle != CameraDroneLifecycle.Reentry)
                {
                    ActiveShotKind = s.ShotKind;
                    ActiveCamPos = s.Pos;
                    ActiveLookTarget = ResolveDroneKillLookTarget(in s, AnchorPos);
                    ActiveFovDeg = s.FovDeg > 1f ? s.FovDeg : CameraDroneSwarm.DefaultCameraFovDeg;
                    foundLive = true;
                    break;
                }
            }

            if (!foundLive)
            {
                // Swatted or transitioned to reentry mid-killcam -> degrade seamlessly to procedural orbit
                ClearDroneFeed();
            }
        }
    }

    private static Vector3 ResolveDroneKillLookTarget(in CameraDroneRenderSample sample, Vector3 pivot)
    {
        if (sample.LookTarget != Vector3.Zero &&
            float.IsFinite(sample.LookTarget.X) &&
            float.IsFinite(sample.LookTarget.Y) &&
            float.IsFinite(sample.LookTarget.Z) &&
            Vector3.DistanceSquared(sample.LookTarget, pivot) <= 25f * 25f)
        {
            return sample.LookTarget;
        }
        return pivot + new Vector3(0f, 0.65f, 0f);
    }

    public static double EvaluateSoloTimeScale(float elapsedRealSec)
    {
        if (elapsedRealSec <= 0f)
        {
            return 1.0;
        }
        if (elapsedRealSec < SoloEaseInRealSec)
        {
            float u = Math.Clamp(elapsedRealSec / SoloEaseInRealSec, 0f, 1f);
            float s = u * u * (3f - 2f * u);
            return 1.0 + (SoloMinTimeScale - 1.0) * s;
        }
        if (elapsedRealSec <= SoloHoldEndRealSec)
        {
            return SoloMinTimeScale;
        }
        if (elapsedRealSec < SoloDurationRealSec)
        {
            float u = Math.Clamp((elapsedRealSec - SoloHoldEndRealSec) / SoloEaseOutRealSec, 0f, 1f);
            float easeOut = 1.0f - MathF.Pow(1.0f - u, 3.0f);
            return SoloMinTimeScale + (1.0 - SoloMinTimeScale) * easeOut;
        }
        return 1.0;
    }

    private static bool IsPatronSpectator(MatchState state, int spectatorId)
    {
        var specs = state.Spectators.Spectators;
        for (int i = 0; i < specs.Count; i++)
        {
            if (specs[i].Id == spectatorId)
            {
                return specs[i].Tier == SpectatorTier.Patron;
            }
        }
        return false;
    }

    private static bool TargetExists(IClientArenaSession session, KillCamTargetKind kind, int targetId)
    {
        var state = session.ViewState;
        if (kind == KillCamTargetKind.Contender)
        {
            return targetId >= 0 && targetId < state.Contenders.Count;
        }
        if (kind == KillCamTargetKind.Spectator)
        {
            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].Id == targetId)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryResolveTargetPose(
        IClientArenaSession session,
        KillCamTargetKind kind,
        int targetId,
        float alpha,
        out Vector3 pivot,
        out float orbitDist) =>
        TryResolveTargetPose(session, kind, targetId, alpha, requireDead: false, out pivot, out orbitDist);

    private static bool TryResolveTargetPose(
        IClientArenaSession session,
        KillCamTargetKind kind,
        int targetId,
        float alpha,
        bool requireDead,
        out Vector3 pivot,
        out float orbitDist)
    {
        var state = session.ViewState;
        if (kind == KillCamTargetKind.Contender)
        {
            if (targetId < 0 || targetId >= state.Contenders.Count)
            {
                pivot = Vector3.Zero;
                orbitDist = 9.0f;
                return false;
            }

            var c = state.Contenders[targetId];
            if (requireDead && (c.Alive || c.IsInDropPod))
            {
                pivot = Vector3.Zero;
                orbitDist = 9.0f;
                return false;
            }

            var (pos, _, _) = session.GetInterpolatedContenderPose(targetId, alpha);
            float groundY = state.Terrain.SampleHeight(pos.X, pos.Z);
            pivot = new Vector3(pos.X, MathF.Max(groundY + 1.8f, pos.Y), pos.Z);

            var spec = c.Grid.Spec;
            float radius = MathF.Max(spec.HalfWidth, MathF.Max(spec.HalfHeight, spec.HalfLength));
            orbitDist = Math.Clamp(radius * 2.4f + 4.5f, MinOrbitDistanceMeters, MaxOrbitDistanceMeters);
            return true;
        }

        if (kind == KillCamTargetKind.Spectator)
        {
            SpectatorState? found = null;
            var specs = state.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].Id == targetId)
                {
                    found = specs[i];
                    break;
                }
            }
            if (found is null || (requireDead && found.Alive))
            {
                pivot = Vector3.Zero;
                orbitDist = 9.0f;
                return false;
            }

            var (pos, _, _) = session.GetInterpolatedSpectatorPose(targetId, alpha);
            float groundY = state.Terrain.SampleHeight(pos.X, pos.Z);
            pivot = new Vector3(pos.X, MathF.Max(groundY + 1.8f, pos.Y), pos.Z);

            var spec = found.Grid.Spec;
            float radius = MathF.Max(spec.HalfWidth, MathF.Max(spec.HalfHeight, spec.HalfLength));
            orbitDist = Math.Clamp(radius * 2.4f + 4.5f, MinOrbitDistanceMeters, MaxOrbitDistanceMeters);
            return true;
        }

        pivot = Vector3.Zero;
        orbitDist = 9.0f;
        return false;
    }
}
