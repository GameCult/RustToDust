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
        private readonly bool _usesLobby;

        public ListenHostArenaSession(
            IPAddress bindAddress,
            int port,
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            int maxHumans = MatchState.ContenderCount,
            bool startInLobby = false,
            string serverName = "Rust to Dust",
            int minHumansToStart = 1,
            byte squadSize = 1,
            bool allowAllCosmetics = true,
            IReadOnlyDictionary<string, byte[]>? trustedIssuerPublicKeys = null,
            CosmeticLoadout? hostCosmetics = null,
            byte[]? rpkSeed = null,
            int? pingPort = null)
        {
            _usesLobby = startInLobby;
            _host = new ServerMatchHost(
                bindAddress,
                port,
                seed,
                mapKind,
                maxHumans: maxHumans,
                autoRestartSec: 0,
                allowClientReset: false,
                hostContenderId: 0,
                startInLobby: startInLobby,
                serverName: serverName,
                minHumansToStart: minHumansToStart,
                restartToLobby: startInLobby,
                squadSize: squadSize,
                allowAllCosmetics: allowAllCosmetics,
                trustedIssuerPublicKeys: trustedIssuerPublicKeys,
                hostCosmetics: hostCosmetics,
                rpkSeed: rpkSeed,
                pingPort: pingPort);
        }

        public ServerMatchHost Host => _host;
        public bool DeferHostLoadedAck
        {
            get => _host.DeferHostLoadedAck;
            set => _host.DeferHostLoadedAck = value;
        }
        public bool IsAwaitingLoadBarrier => _host.IsAwaitingLoadBarrier;
        public MatchState ViewState => _host.Session.State;
        public int LocalContenderId => 0;
        public ContenderState LocalContender => _host.Session.State.Contenders[0];
        public TargetLockState LocalTargetLock => LocalContender.TargetLock;

        public ClientMatchOutcome LocalOutcome =>
            _host.Session.State.Phase == MatchPhase.Lobby
                ? ClientMatchOutcome.Active
                : _host.Session.State.Phase == MatchPhase.Active
                    ? ((LocalContender.Alive || LocalContender.WaitingForRespawn) ? ClientMatchOutcome.Active : ClientMatchOutcome.Defeat)
                    : ((_host.Session.State.WinnerContenderId == 0 ||
                        (_host.Session.State.WinnerContenderId.HasValue && _host.Session.State.AreAllies(0, _host.Session.State.WinnerContenderId.Value)))
                        ? ClientMatchOutcome.Victory
                        : ClientMatchOutcome.Defeat);

        public int LocalDetectedByCount =>
            _host.Session.State.TryGetObserverState(0, out var obs) && obs is not null ? obs.DetectedByCount : 0;

        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem)
        {
            if (_host.Session.State.TryGetObserverState(0, out var obs) && obs is not null)
            {
                return obs.TryGetContenderContact(contenderId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem)
        {
            if (_host.Session.State.TryGetObserverState(0, out var obs) && obs is not null)
            {
                return obs.TryGetSpectatorContact(spectatorId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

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
        public LobbySnapshotDto? LobbyState => _host.BuildLobbySnapshotDto();

        public bool IsContenderVisible(int contenderId) => true;
        public bool IsSpectatorVisible(int spectatorId) => true;

        public void BeginRenderFrame(double dt, float physicsAlpha)
        {
            _host.PollStatelessPings();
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

        public bool RequestJettisonCargo(int cargoIndex) =>
            _host.TryJettisonHostModule(isMounted: false, cargoIndex, string.Empty);

        public bool RequestJettisonMounted(string hardpointId) =>
            _host.TryJettisonHostModule(isMounted: true, -1, hardpointId);

        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) =>
            _host.SetHostWeaponGroupMask(hardpointId, groupMask);

        public bool RequestToggleChainFireGroup(int groupIndex) =>
            _host.ToggleHostChainFireGroup(groupIndex);

        public bool RequestAutoAssignWeaponGroups() =>
            _host.AutoAssignHostWeaponGroups();

        public void RepairArenaScars() => _host.RepairArenaScars();

        public void RequestNewMatch(int seed, ArenaMapKind mapKind) =>
            _host.ResetMatch(seed, mapKind, startInLobby: _usesLobby);

        public void NotifyClientMapLoaded() => _host.NotifyHostClientLoaded();

        public bool SetLobbyReady(bool ready) => _host.SetLobbyReady(0, ready);
        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind) => _host.ConfigureLobby(0, seed, mapKind);
        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind, byte squadSize) => _host.ConfigureLobby(0, seed, mapKind, squadSize);
        public bool RequestLobbySquad(byte targetSquadId) => _host.MovePeerToSquad(0, targetSquadId);
        public bool RequestLobbyStart() => _host.LaunchFromLobby(0);
        public void ApplyAuthoritativeWeather(WeatherState weather) => _host.ApplyAuthoritativeWeather(weather, emitEvent: true);
        public bool RequestSetWeatherMode(WeatherMode mode) => _host.SetWeatherMode(mode);
        public bool RequestSetEnvironment(WeatherMode weatherMode, TimeOfDayMode timeOfDayMode) =>
            _host.SetEnvironment(weatherMode, timeOfDayMode);

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) =>
            _host.Session.GetInterpolatedContenderPose(contenderId, alpha);

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) =>
            _host.Session.GetInterpolatedSpectatorPose(spectatorId, alpha);

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel) =>
            _host.Session.TryGetInterpolatedPodPose(podId, alpha, out pos, out rot, out vel);

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap) =>
            _host.Session.TrySampleInterpolatedWalkerPose(isContender, id, alpha, out snap);

        public int CameraDroneCapacity => _host.Session.State.CameraDrones?.Count ?? 0;

        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest) =>
            _host.Session.State.CameraDrones?.SampleRenderStates(alpha, dest) ?? 0;

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = _host.Session.CastWorldRayClosest(origin, translation);
            return new ClientRayHit(
                hit.Hit,
                hit.StableId,
                new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z),
                new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z),
                hit.Fraction);
        }

        public ClientRayHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = _host.Session.CastStaticWorldRayClosest(origin, translation);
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
