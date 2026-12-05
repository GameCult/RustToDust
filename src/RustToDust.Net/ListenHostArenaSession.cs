using System;
using System.Collections.Generic;
using System.Net;
using System.Numerics;
using RustToDust.Core;

namespace RustToDust.Net
{
    public sealed class ListenHostArenaSession : IClientArenaSession
    {
        private readonly ServerMatchHost _host;

        public ListenHostArenaSession(
            IPAddress bindAddress,
            int port,
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            int maxHumans = MatchState.ContenderCount)
        {
            _host = new ServerMatchHost(
                bindAddress,
                port,
                seed,
                mapKind,
                maxHumans: maxHumans,
                autoRestartSec: 0,
                allowClientReset: false,
                hostContenderId: 0);
        }

        public ServerMatchHost Host => _host;
        public MatchState ViewState => _host.Session.State;
        public int LocalContenderId => 0;
        public ContenderState LocalContender => _host.Session.State.Contenders[0];

        public ClientMatchOutcome LocalOutcome =>
            _host.Session.State.Phase == MatchPhase.Active
                ? ((LocalContender.Alive || LocalContender.WaitingForRespawn) ? ClientMatchOutcome.Active : ClientMatchOutcome.Defeat)
                : (_host.Session.State.WinnerContenderId == 0 ? ClientMatchOutcome.Victory : ClientMatchOutcome.Defeat);

        public int LocalDetectedByCount =>
            _host.Session.State.ObserverStates.TryGetValue(0, out var obs) ? obs.DetectedByCount : 0;

        public IReadOnlyDictionary<int, PlayerContactMemory> LocalContenderContacts =>
            _host.Session.State.ObserverStates.TryGetValue(0, out var obs) ? obs.ContenderContacts : _host.Session.State.EmptyContacts;

        public IReadOnlyDictionary<int, PlayerContactMemory> LocalSpectatorContacts =>
            _host.Session.State.ObserverStates.TryGetValue(0, out var obs) ? obs.SpectatorContacts : _host.Session.State.EmptyContacts;

        public NetworkStatusSnapshot ConnectionStatus =>
            new(
                NetworkMode.ListenHost,
                Connected: true,
                PingMs: 0,
                ConnectedHumans: _host.ConnectedHumanCount,
                MaxHumans: MatchState.ContenderCount,
                StateLabel: $"HOST :{_host.BoundPort} ({_host.ConnectedHumanCount}/12)");

        public IReadOnlyList<OrbitalPod> ActivePods => _host.Session.State.OrbitalDrop.ActivePods;
        public DropWaveState DropWaveState => _host.Session.State.OrbitalDrop.WaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => _host.Session.State.PodEvents;

        public bool IsContenderVisible(int contenderId) => true;
        public bool IsSpectatorVisible(int spectatorId) => true;

        public void BeginRenderFrame(double dt, float physicsAlpha)
        {
        }

        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick)
        {
            if (!isPhysicsTick) return;
            _host.SetHostInput(input);
            _host.StepOnce(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        public void DrainSimEvents(List<ISimEvent> dest) => _host.DrainHostEvents(dest);

        public bool RequestEquipCargo(int cargoIndex, string hardpointId) =>
            _host.TryEquipHostCargo(cargoIndex, hardpointId);

        public void RequestNewMatch(int seed, ArenaMapKind mapKind) =>
            _host.ResetMatch(seed, mapKind);

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) =>
            _host.Session.GetInterpolatedContenderPose(contenderId, alpha);

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) =>
            _host.Session.GetInterpolatedSpectatorPose(spectatorId, alpha);

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap) =>
            _host.Session.TrySampleInterpolatedWalkerPose(isContender, id, alpha, out snap);

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = _host.Session.World.CastRayClosest((origin.X, origin.Y, origin.Z), (translation.X, translation.Y, translation.Z));
            return new ClientRayHit(
                hit.Hit,
                hit.StableId,
                new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z),
                new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z),
                hit.Fraction);
        }

        public void Dispose()
        {
            _host.Dispose();
        }
    }
}
