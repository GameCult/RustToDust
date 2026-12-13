using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RustToDust.Client;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class KillShotCamTests
{
    private sealed class FakeClientSession : IClientArenaSession
    {
        private readonly HashSet<int> _visibleContenders = new();
        private readonly ObserverDetectionState _localContacts = new();
        public List<CameraDroneRenderSample> LiveDrones { get; } = new();

        public FakeClientSession(NetworkMode mode = NetworkMode.Solo, byte squadSize = 1)
        {
            ViewState = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, squadSize: squadSize);
            ConnectionStatus = new NetworkStatusSnapshot(mode, Connected: true, PingMs: mode == NetworkMode.Solo ? 0 : 25, ConnectedHumans: 1, MaxHumans: 12, StateLabel: "Active");

            // Park all contenders well away (> 300m) from local (0, 0) so tests isolate single gates cleanly
            var local = ViewState.Contenders[0];
            local.X = 0f;
            local.Z = 0f;
            local.Y = ViewState.Terrain.SampleHeight(0f, 0f) + local.Grid.Spec.HalfHeight;

            for (int i = 1; i < ViewState.Contenders.Count; i++)
            {
                var c = ViewState.Contenders[i];
                c.X = 340f + i * 10f;
                c.Z = 340f;
                c.Y = ViewState.Terrain.SampleHeight(c.X, c.Z) + c.Grid.Spec.HalfHeight;
            }
        }

        public MatchState ViewState { get; }
        public int LocalContenderId => 0;
        public ContenderState LocalContender => ViewState.Contenders[0];
        public ClientMatchOutcome LocalOutcome => ClientMatchOutcome.Active;
        public int LocalDetectedByCount => 0;
        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem) => _localContacts.TryGetContenderContact(contenderId, out mem);
        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem) => _localContacts.TryGetSpectatorContact(spectatorId, out mem);
        public NetworkStatusSnapshot ConnectionStatus { get; set; }
        public IReadOnlyList<OrbitalPod> ActivePods => Array.Empty<OrbitalPod>();
        public DropWaveState DropWaveState => default;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => Array.Empty<DropPodLifecycleEvent>();

        public void SetContenderVisible(int id, bool visible)
        {
            if (visible) _visibleContenders.Add(id);
            else _visibleContenders.Remove(id);
        }

        public bool IsContenderVisible(int contenderId) => contenderId == 0 || _visibleContenders.Contains(contenderId);
        public bool IsSpectatorVisible(int spectatorId) => true;

        public void BeginRenderFrame(double dt, float physicsAlpha) { }
        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick) { }
        public void DrainSimEvents(List<ISimEvent> dest) { }
        public bool RequestEquipCargo(int cargoIndex, string hardpointId) => false;
        public bool RequestJettisonCargo(int cargoIndex) => false;
        public bool RequestJettisonMounted(string hardpointId) => false;
        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) => false;
        public bool RequestToggleChainFireGroup(int groupIndex) => false;
        public bool RequestAutoAssignWeaponGroups() => false;
        public void RequestNewMatch(int seed, ArenaMapKind mapKind) { }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha)
        {
            var c = ViewState.Contenders[contenderId];
            return (new Vector3(c.X, c.Y, c.Z), Quaternion.Identity, Vector3.Zero);
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha)
        {
            var s = ViewState.Spectators.Spectators.First(x => x.Id == spectatorId);
            return (new Vector3(s.X, s.Y, s.Z), Quaternion.Identity, Vector3.Zero);
        }

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel)
        {
            pos = default;
            rot = Quaternion.Identity;
            vel = default;
            return false;
        }

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
        {
            snap = default;
            return false;
        }

        public int CameraDroneCapacity => LiveDrones.Count;

        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest)
        {
            int written = 0;
            for (int i = 0; i < LiveDrones.Count && written < dest.Length; i++)
            {
                if (LiveDrones[i].Lifecycle == CameraDroneLifecycle.DestroyedPause)
                {
                    continue;
                }
                dest[written++] = LiveDrones[i];
            }
            return written;
        }

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation) => default;
        public void Dispose() { }
    }

    [Fact]
    public void TriggerFiltering_AllowsLocalContenderAndPatron_SuppressesTouristNonLocalAndCooldown()
    {
        var session = new FakeClientSession();
        var cam = new KillShotCamController();
        var victim = session.ViewState.Contenders[1];
        victim.X = 50f;
        victim.Z = 20f;
        victim.Y = session.ViewState.Terrain.SampleHeight(victim.X, victim.Z) + victim.Grid.Spec.HalfHeight;

        var tourist = session.ViewState.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Tourist);
        var patron = session.ViewState.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);

        // 1. Disabled -> stays Idle
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: false);
        Assert.False(cam.IsActive);
        Assert.Equal(0, cam.ActivationCount);

        // 2. Non-local killer or spectator killer -> stays Idle
        cam.ConsumeEvents(
            new ISimEvent[]
            {
                new ContenderEliminatedEvent { KillerId = 2, VictimId = 1, IsSpectatorKiller = false },
                new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = true }
            },
            session,
            realTimeSec: 10.0f,
            enabled: true);
        Assert.False(cam.IsActive);

        // 3. Tourist spectator kill -> stays Idle
        cam.ConsumeEvents(
            new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = tourist.Id, KillerContenderId = 0 } },
            session,
            realTimeSec: 10.0f,
            enabled: true);
        Assert.False(cam.IsActive);

        // 4. Local contender kill -> activates SoloDilated
        victim.Lifecycle = ContenderLifecycle.Eliminated;
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: true);
        Assert.True(cam.IsActive);
        Assert.Equal(KillShotCamMode.SoloDilated, cam.Mode);
        Assert.Equal(1, cam.ActivationCount);
        Assert.Equal(KillCamTargetKind.Contender, cam.TargetKind);
        Assert.Equal(1, cam.TargetId);

        // Complete at 11.95s (step in <=0.25s frames matching KillShotCamController dt clamp)
        for (int s = 0; s < 13; s++)
        {
            cam.Step(0.15f, session, realTimeSec: 10.0f + (s + 1) * 0.15f);
        }
        Assert.False(cam.IsActive);
        Assert.Equal(KillShotCamCancelReason.Completed, cam.LastCancelReason);

        // 5. Patron kill inside 5.5s cooldown (11.95 + 3.0 = 14.95s) -> suppressed
        cam.ConsumeEvents(
            new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = patron.Id, KillerContenderId = 0 } },
            session,
            realTimeSec: 14.95f,
            enabled: true);
        Assert.False(cam.IsActive);
        Assert.Equal(1, cam.ActivationCount);

        // 6. Patron kill after 5.5s cooldown (11.95 + 5.6 = 17.55s) -> activates!
        cam.ConsumeEvents(
            new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = patron.Id, KillerContenderId = 0 } },
            session,
            realTimeSec: 17.55f,
            enabled: true);
        Assert.True(cam.IsActive);
        Assert.Equal(2, cam.ActivationCount);
        Assert.Equal(KillCamTargetKind.Spectator, cam.TargetKind);
        Assert.Equal(patron.Id, cam.TargetId);
    }

    [Fact]
    public void AllFiveDangerGates_PreventActivation_AndMidOrbitHitAbortsImmediately()
    {
        var killBatch = new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } };

        // Gate 1a: Local not Alive
        {
            var s = new FakeClientSession();
            s.LocalContender.Lifecycle = ContenderLifecycle.Eliminated;
            var cam = new KillShotCamController();
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);
        }

        // Gate 1b: Local WaitingForRespawn
        {
            var s = new FakeClientSession();
            s.LocalContender.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
            var cam = new KillShotCamController();
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);
        }

        // Gate 1c: Local IsInDropPod
        {
            var s = new FakeClientSession();
            s.LocalContender.Lifecycle = ContenderLifecycle.Deploying;
            var cam = new KillShotCamController();
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);
        }

        // Gate 2: Outside SafeRadius - 12m margin
        {
            var s = new FakeClientSession();
            s.ViewState.Spectators.SetReplicatedSafeRadius(100f);
            s.LocalContender.X = 89.0f; // > 100 - 12 = 88m
            s.LocalContender.Z = 0f;
            var cam = new KillShotCamController();
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);
        }

        // Gate 3: Damaging HitImpactEvent within 1.50s
        {
            var s = new FakeClientSession();
            var cam = new KillShotCamController();
            cam.ConsumeEvents(
                new ISimEvent[]
                {
                    new HitImpactEvent { TargetKind = (byte)HitTargetKind.Contender, TargetId = 0, ArmorDamage = 12f }
                },
                s,
                realTimeSec: 10.0f,
                enabled: true);
            cam.ConsumeEvents(killBatch, s, realTimeSec: 11.40f, enabled: true);
            Assert.False(cam.IsActive);

            // At 11.55s (>= 1.50s) -> allowed!
            cam.ConsumeEvents(killBatch, s, realTimeSec: 11.55f, enabled: true);
            Assert.True(cam.IsActive);

            // Mid-orbit damaging hit -> immediate Danger abort and time scale 1.0
            cam.Step(0.25f, s, realTimeSec: 11.80f);
            Assert.True(cam.TargetTimeScale < 0.25);
            cam.ConsumeEvents(
                new ISimEvent[]
                {
                    new HitImpactEvent { TargetKind = (byte)HitTargetKind.Contender, TargetId = 0, CoreDamage = 5f }
                },
                s,
                realTimeSec: 11.82f,
                enabled: true);
            Assert.False(cam.IsActive);
            Assert.Equal(KillShotCamCancelReason.Danger, cam.LastCancelReason);
            Assert.Equal(1.0, cam.TargetTimeScale);
        }

        // Gate 4: Hostile contender <= 65m (even invisible) OR <= 140m when visible; allies ignored
        {
            var s = new FakeClientSession(squadSize: 3);
            var ally = s.ViewState.Contenders[1]; // Squad 0 ally
            ally.X = 20f;
            ally.Z = 0f;
            var victim = s.ViewState.Contenders[3]; // Squad 1 victim
            victim.X = 50f;
            victim.Z = 0f;
            var otherEnemy = s.ViewState.Contenders[4]; // Squad 1 other enemy
            otherEnemy.X = 64f;
            otherEnemy.Z = 0f;
            otherEnemy.Y = s.LocalContender.Y;
            s.SetContenderVisible(4, false);

            var enemyKill = new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 3, IsSpectatorKiller = false } };

            // Invisible enemy at 64m -> blocked!
            var cam = new KillShotCamController();
            cam.ConsumeEvents(enemyKill, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);

            // Move enemy to 100m, still invisible -> allowed (ally at 20m is ignored)!
            otherEnemy.X = 100f;
            cam.ConsumeEvents(enemyKill, s, realTimeSec: 10f, enabled: true);
            Assert.True(cam.IsActive);
            cam.Reset();

            // Same 100m enemy NOW visible (<= 140m) -> blocked!
            s.SetContenderVisible(4, true);
            cam.ConsumeEvents(enemyKill, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);

            // Visible enemy at 150m (> 140m) -> allowed!
            otherEnemy.X = 150f;
            cam.ConsumeEvents(enemyKill, s, realTimeSec: 10f, enabled: true);
            Assert.True(cam.IsActive);
        }

        // Gate 5: Provoked/Cleared non-neutral spectator targeting local contender
        {
            var s = new FakeClientSession();
            var spec = s.ViewState.Spectators.Spectators[0];
            spec.Stance = SpectatorStance.Provoked;
            spec.TargetContenderId = 0;

            var cam = new KillShotCamController();
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.False(cam.IsActive);

            // Targeting someone else -> allowed
            spec.TargetContenderId = 2;
            cam.ConsumeEvents(killBatch, s, realTimeSec: 10f, enabled: true);
            Assert.True(cam.IsActive);
        }
    }

    [Fact]
    public void SoloCurve_Hits018xAndFinishesOnRealWallClock_WhileMultiplayerStaysStrict10()
    {
        // Solo dilated curve check
        var soloSession = new FakeClientSession(NetworkMode.Solo);
        var soloCam = new KillShotCamController();
        soloCam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            soloSession,
            realTimeSec: 5.0f,
            enabled: true);
        Assert.True(soloCam.IsActive);

        // Advance using 60Hz unscaled wall-clock steps (sim time would only advance ~0.34s, real time advances 1.90s!)
        const float dt = 1f / 60f;
        float realTime = 5.0f;
        double minScale = 1.0;
        int steps = 0;
        while (soloCam.IsActive && steps < 300)
        {
            realTime += dt;
            soloCam.Step(dt, soloSession, realTime);
            steps++;
            if (soloCam.IsActive && soloCam.ElapsedRealSec >= 0.12f && soloCam.ElapsedRealSec <= 1.60f)
            {
                Assert.Equal(0.18, soloCam.TargetTimeScale, precision: 3);
            }
            if (soloCam.TargetTimeScale < minScale)
            {
                minScale = soloCam.TargetTimeScale;
            }
        }

        Assert.False(soloCam.IsActive);
        Assert.Equal(KillShotCamCancelReason.Completed, soloCam.LastCancelReason);
        Assert.Equal(1.0, soloCam.TargetTimeScale);
        Assert.Equal(0f, soloCam.FovOffsetDeg);
        Assert.InRange(minScale, 0.179, 0.181);
        // 1.90s / (1/60s) = 114 steps
        Assert.InRange(steps, 113, 115);

        // Multiplayer ListenHost & RemoteClient MUST keep TargetTimeScale == 1.0 on EVERY tick
        foreach (var mpMode in new[] { NetworkMode.ListenHost, NetworkMode.RemoteClient })
        {
            var mpSession = new FakeClientSession(mpMode);
            var mpCam = new KillShotCamController();
            mpCam.ConsumeEvents(
                new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
                mpSession,
                realTimeSec: 20.0f,
                enabled: true);
            Assert.True(mpCam.IsActive);
            Assert.Equal(KillShotCamMode.MultiplayerRealTime, mpCam.Mode);
            Assert.Equal(1.0, mpCam.TargetTimeScale);

            float mpTime = 20.0f;
            int mpSteps = 0;
            while (mpCam.IsActive && mpSteps < 200)
            {
                mpTime += dt;
                mpCam.Step(dt, mpSession, mpTime);
                mpSteps++;
                Assert.Equal(1.0, mpCam.TargetTimeScale);
            }
            Assert.False(mpCam.IsActive);
            Assert.Equal(KillShotCamCancelReason.Completed, mpCam.LastCancelReason);
            Assert.InRange(mpSteps, 98, 100); // 1.65s * 60 = 99
        }
    }

    [Fact]
    public void PlayerInputCancel_MultiplayerIsZeroGrace_SoloHas025sMouseGrace()
    {
        var killBatch = new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } };

        // Multiplayer: mouse motion > 4px cancels at t = 0.01s (0 grace)
        var mpSession = new FakeClientSession(NetworkMode.RemoteClient);
        var mpCam = new KillShotCamController();
        mpCam.ConsumeEvents(killBatch, mpSession, realTimeSec: 10.0f, enabled: true);
        mpCam.Step(0.01f, mpSession, realTimeSec: 10.01f);
        Assert.True(mpCam.IsActive);

        // Tiny <= 4px jitter ignored
        Assert.False(mpCam.NotifyPlayerInput(KillCamInputKind.MouseMotion, mouseDeltaPx: 3.5f, realTimeSec: 10.01f));
        Assert.True(mpCam.IsActive);

        // > 4px mouse motion cancels immediately in MP
        Assert.True(mpCam.NotifyPlayerInput(KillCamInputKind.MouseMotion, mouseDeltaPx: 5.0f, realTimeSec: 10.01f));
        Assert.False(mpCam.IsActive);
        Assert.Equal(KillShotCamCancelReason.PlayerInput, mpCam.LastCancelReason);

        // Solo: mouse motion > 4px ignored during 0.25s post-trigger grace, then cancels >= 0.25s
        var soloSession = new FakeClientSession(NetworkMode.Solo);
        var soloCam = new KillShotCamController();
        soloCam.ConsumeEvents(killBatch, soloSession, realTimeSec: 20.0f, enabled: true);
        soloCam.Step(0.15f, soloSession, realTimeSec: 20.15f);
        Assert.False(soloCam.NotifyPlayerInput(KillCamInputKind.MouseMotion, mouseDeltaPx: 12.0f, realTimeSec: 20.15f));
        Assert.True(soloCam.IsActive);

        soloCam.Step(0.11f, soloSession, realTimeSec: 20.26f); // elapsed = 0.26s >= 0.25s
        Assert.True(soloCam.NotifyPlayerInput(KillCamInputKind.MouseMotion, mouseDeltaPx: 5.0f, realTimeSec: 20.26f));
        Assert.False(soloCam.IsActive);
        Assert.Equal(KillShotCamCancelReason.PlayerInput, soloCam.LastCancelReason);
        Assert.Equal(1.0, soloCam.TargetTimeScale);

        // Solo: KeyOrButton cancels immediately at t = 0s
        soloCam.ConsumeEvents(killBatch, soloSession, realTimeSec: 30.0f, enabled: true);
        Assert.True(soloCam.IsActive);
        Assert.True(soloCam.NotifyPlayerInput(KillCamInputKind.KeyOrButton, 0f, realTimeSec: 30.0f));
        Assert.False(soloCam.IsActive);
        Assert.Equal(KillShotCamCancelReason.PlayerInput, soloCam.LastCancelReason);
        Assert.Equal(1.0, soloCam.TargetTimeScale);
    }

    [Fact]
    public void OrbitGeometry_TracksMovingWreck_PicksClearerSide_AndSweepsSmoothly()
    {
        var session = new FakeClientSession(NetworkMode.Solo);
        var victim = session.ViewState.Contenders[1];
        victim.X = 0f;
        victim.Z = 40f;
        victim.Lifecycle = ContenderLifecycle.Eliminated;

        var cam = new KillShotCamController();
        // Force minus side (-38 deg) to have longer clearance
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: true,
            rayClearance: (_, dir, maxDist) => dir.X > 0f ? maxDist : 3.0f); // -38 deg puts camera on +X (clearer)

        Assert.True(cam.IsActive);
        Assert.InRange(cam.OrbitDistanceMeters, KillShotCamController.MinOrbitDistanceMeters, KillShotCamController.MaxOrbitDistanceMeters);
        Assert.Equal(-8.0f, cam.FovOffsetDeg, precision: 2);
        Assert.InRange(cam.OrbitPitchRad, -0.22f, -0.20f); // -12 deg

        float startAz = cam.OrbitAzimuthRad;
        victim.X = 12f;
        victim.Z = 48f;
        for (int s = 0; s < 10; s++)
        {
            cam.Step(0.095f, session, realTimeSec: 10.0f + (s + 1) * 0.095f);
        }

        Assert.Equal(12f, cam.AnchorPos.X, precision: 2);
        Assert.Equal(48f, cam.AnchorPos.Z, precision: 2);
        Assert.NotEqual(startAz, cam.OrbitAzimuthRad);
        Assert.True(cam.FovOffsetDeg > -8.0f && cam.FovOffsetDeg < 0f);
    }

    [Fact]
    public void VictimRespawnMidOrbit_FreezesAnchorOnWreck_InsteadOfTeleportingToDropPod()
    {
        var session = new FakeClientSession(NetworkMode.Solo);
        var victim = session.ViewState.Contenders[1];
        victim.X = 18f;
        victim.Z = 75f;
        victim.Y = session.ViewState.Terrain.SampleHeight(victim.X, victim.Z) + victim.Grid.Spec.HalfHeight;
        victim.Lifecycle = ContenderLifecycle.Eliminated;

        var cam = new KillShotCamController();
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: true);
        Assert.True(cam.IsActive);

        cam.Step(0.20f, session, realTimeSec: 10.20f);
        Vector3 wreckAnchor = cam.AnchorPos;

        // Simulate DropWave respawning the killed contender into an orbital drop pod at 1,620m AGL
        victim.Lifecycle = ContenderLifecycle.Deploying;
        victim.X = -220f;
        victim.Y = 1620f;
        victim.Z = 310f;

        cam.Step(0.20f, session, realTimeSec: 10.40f);
        Assert.True(cam.IsActive);
        float drift = Vector3.Distance(cam.AnchorPos, wreckAnchor);
        Assert.True(drift < 0.01f, $"Expected AnchorPos frozen on wreck when victim respawns, drifted {drift:F2}m");
    }

    [Fact]
    public void DisabledOrPausedKill_DoesNotBurnCooldown_WhenReEnabledImmediately()
    {
        var session = new FakeClientSession(NetworkMode.Solo);
        var victim = session.ViewState.Contenders[1];
        victim.X = 50f;
        victim.Z = 0f;
        victim.Lifecycle = ContenderLifecycle.Eliminated;

        var cam = new KillShotCamController();
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: false);
        Assert.False(cam.IsActive);
        Assert.Equal(0, cam.ActivationCount);

        var patron = session.ViewState.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);
        cam.ConsumeEvents(
            new ISimEvent[] { new SpectatorDestroyedEvent { SpectatorId = patron.Id, KillerContenderId = 0 } },
            session,
            realTimeSec: 10.10f,
            enabled: true);
        Assert.True(cam.IsActive);
        Assert.Equal(1, cam.ActivationCount);
    }

    [Fact]
    public void KillShotCam_ConsumesHighestScoringLiveDrone_AndFallsBackWhenSwatted()
    {
        var session = new FakeClientSession(NetworkMode.Solo);
        var victim = session.ViewState.Contenders[1];
        victim.X = 48f;
        victim.Z = 12f;
        victim.Y = session.ViewState.Terrain.SampleHeight(victim.X, victim.Z) + victim.Grid.Spec.HalfHeight;
        victim.Lifecycle = ContenderLifecycle.Eliminated;

        Vector3 victimPos = new(victim.X, victim.Y, victim.Z);

        // Inject drones:
        // - Drone 1: DestroyedPause (even with score 0.99, must be ignored)
        // - Drone 2: Occluded (at X < 0 where test rayClearance returns short hit, even with score 0.95)
        // - Drone 3: Clear LOS, low score (0.35)
        // - Drone 4: Clear LOS, highest score (0.88), CrossfireTwoShot with custom FOV 70
        session.LiveDrones.Add(new CameraDroneRenderSample(
            DroneId: 1,
            Pos: victimPos + new Vector3(12f, 16f, 0f),
            Vel: Vector3.Zero,
            Yaw: 0f,
            Pitch: -0.4f,
            Lifecycle: CameraDroneLifecycle.DestroyedPause,
            Intensity: CameraDroneIntensity.Promising,
            HealthQuarter: 0,
            SpotlightOn: false,
            LookTarget: victimPos + new Vector3(0f, 1f, 0f),
            FovDeg: 58f,
            ShotKind: CameraDroneShotKind.SlowHeroOrbit,
            ShotScore: 0.99f));

        session.LiveDrones.Add(new CameraDroneRenderSample(
            DroneId: 2,
            Pos: victimPos + new Vector3(-24f, 18f, 0f),
            Vel: Vector3.Zero,
            Yaw: 0f,
            Pitch: -0.4f,
            Lifecycle: CameraDroneLifecycle.Tracking,
            Intensity: CameraDroneIntensity.Promising,
            HealthQuarter: 3,
            SpotlightOn: true,
            LookTarget: victimPos + new Vector3(0f, 1f, 0f),
            FovDeg: 50f,
            ShotKind: CameraDroneShotKind.OverShoulder,
            ShotScore: 0.95f));

        session.LiveDrones.Add(new CameraDroneRenderSample(
            DroneId: 3,
            Pos: victimPos + new Vector3(28f, 22f, 12f),
            Vel: Vector3.Zero,
            Yaw: 0f,
            Pitch: -0.4f,
            Lifecycle: CameraDroneLifecycle.Tracking,
            Intensity: CameraDroneIntensity.Ambient,
            HealthQuarter: 3,
            SpotlightOn: true,
            LookTarget: victimPos + new Vector3(0f, 1f, 0f),
            FovDeg: 78f,
            ShotKind: CameraDroneShotKind.HighEstablishing,
            ShotScore: 0.35f));

        Vector3 drone4Pos0 = victimPos + new Vector3(18f, 16f, -14f);
        Vector3 drone4Look0 = victimPos + new Vector3(1.5f, 1.4f, -0.5f);
        session.LiveDrones.Add(new CameraDroneRenderSample(
            DroneId: 4,
            Pos: drone4Pos0,
            Vel: new Vector3(2f, 0f, 1f),
            Yaw: 0f,
            Pitch: -0.4f,
            Lifecycle: CameraDroneLifecycle.Tracking,
            Intensity: CameraDroneIntensity.Promising,
            HealthQuarter: 3,
            SpotlightOn: true,
            LookTarget: drone4Look0,
            FovDeg: 70f,
            ShotKind: CameraDroneShotKind.CrossfireTwoShot,
            ShotScore: 0.88f));

        // Ray clearance blocks negative-X direction (drone 2) and leaves +X clear (drones 3, 4)
        float TestRayClearance(Vector3 origin, Vector3 dir, float maxDist) =>
            dir.X < -0.25f ? 3.5f : maxDist;

        var cam = new KillShotCamController();
        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 10.0f,
            enabled: true,
            rayClearance: TestRayClearance);

        Assert.True(cam.IsActive);
        Assert.True(cam.IsUsingDroneFeed);
        Assert.Equal((ushort)4, cam.ActiveDroneId);
        Assert.Equal(CameraDroneShotKind.CrossfireTwoShot, cam.ActiveShotKind);
        Assert.Equal(drone4Pos0, cam.ActiveCamPos);
        Assert.Equal(drone4Look0, cam.ActiveLookTarget);
        Assert.Equal(70f, cam.ActiveFovDeg);

        // Move live drone 4 and verify Step tracks its updated pose & look target
        Vector3 drone4Pos1 = drone4Pos0 + new Vector3(1.2f, 0.4f, 0.8f);
        Vector3 drone4Look1 = drone4Look0 + new Vector3(0.3f, 0.1f, 0.2f);
        session.LiveDrones[3] = session.LiveDrones[3] with { Pos = drone4Pos1, LookTarget = drone4Look1 };

        cam.Step(0.15f, session, realTimeSec: 10.15f);
        Assert.True(cam.IsActive);
        Assert.True(cam.IsUsingDroneFeed);
        Assert.Equal(drone4Pos1, cam.ActiveCamPos);
        Assert.Equal(drone4Look1, cam.ActiveLookTarget);
        float azimuthBeforeFallback = cam.OrbitAzimuthRad;

        // Swat drone 4 mid-killcam -> must degrade seamlessly to procedural orbit (IsActive stays true, IsUsingDroneFeed becomes false)
        session.LiveDrones[3] = session.LiveDrones[3] with { Lifecycle = CameraDroneLifecycle.DestroyedPause };
        cam.Step(0.20f, session, realTimeSec: 10.35f);
        Assert.True(cam.IsActive);
        Assert.False(cam.IsUsingDroneFeed);
        Assert.NotEqual(azimuthBeforeFallback, cam.OrbitAzimuthRad);

        // Complete cooldown & test trigger when ALL nearby drones are swatted -> falls back immediately to procedural orbit
        for (int s = 0; s < 15; s++)
        {
            cam.Step(0.20f, session, realTimeSec: 10.55f + s * 0.20f);
        }
        Assert.False(cam.IsActive);

        session.LiveDrones.Clear();
        session.LiveDrones.Add(new CameraDroneRenderSample(
            DroneId: 5,
            Pos: victimPos + new Vector3(15f, 16f, 0f),
            Vel: Vector3.Zero,
            Yaw: 0f,
            Pitch: -0.4f,
            Lifecycle: CameraDroneLifecycle.DestroyedPause,
            Intensity: CameraDroneIntensity.Ambient,
            HealthQuarter: 0,
            SpotlightOn: false,
            ShotScore: 0.90f));

        cam.ConsumeEvents(
            new ISimEvent[] { new ContenderEliminatedEvent { KillerId = 0, VictimId = 1, IsSpectatorKiller = false } },
            session,
            realTimeSec: 20.0f,
            enabled: true,
            rayClearance: TestRayClearance);

        Assert.True(cam.IsActive);
        Assert.False(cam.IsUsingDroneFeed);
    }
}
