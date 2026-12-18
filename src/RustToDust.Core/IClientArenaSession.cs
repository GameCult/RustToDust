using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public enum ClientMatchOutcome
    {
        Active,
        Victory,
        Defeat
    }

    public enum NetworkMode
    {
        Solo,
        ListenHost,
        RemoteClient
    }

    public readonly record struct NetworkStatusSnapshot(
        NetworkMode Mode,
        bool Connected,
        int PingMs,
        int ConnectedHumans,
        int MaxHumans,
        string StateLabel,
        string? LastError = null);

    public readonly record struct ClientRayHit(
        bool Hit,
        ulong StableId,
        Vector3 Point,
        Vector3 Normal,
        float Fraction);

    public interface IClientArenaSession : IDisposable
    {
        MatchState ViewState { get; }
        int LocalContenderId { get; }
        ContenderState LocalContender { get; }
        ClientMatchOutcome LocalOutcome { get; }
        DeathRecapReport? LocalDeathRecap => LocalContender.LastDeathRecap;
        PlayerMatchStats LocalMatchStats => LocalContender.GetMatchStats(ViewState);
        int LocalDetectedByCount { get; }
        bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem);
        bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem);
        NetworkStatusSnapshot ConnectionStatus { get; }
        IReadOnlyList<OrbitalPod> ActivePods { get; }
        DropWaveState DropWaveState { get; }
        IReadOnlyList<DropPodLifecycleEvent> PodEvents { get; }
        LobbySnapshotDto? LobbyState => null;
        bool IsAwaitingLoadBarrier => false;
        void NotifyClientMapLoaded() { }

        bool IsContenderVisible(int contenderId);
        bool IsSpectatorVisible(int spectatorId);
        TargetLockState LocalTargetLock => LocalContender.TargetLock;
        bool IsTargetVisible(ulong stableId)
        {
            if (!TargetStableIds.TryDecode(stableId, out var kind, out int entityId))
            {
                return false;
            }
            return kind == TargetKind.Contender
                ? IsContenderVisible(entityId)
                : kind == TargetKind.Spectator && IsSpectatorVisible(entityId);
        }

        void BeginRenderFrame(double dt, float physicsAlpha);
        void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick);
        void DrainSimEvents(List<ISimEvent> dest);
        bool RequestEquipCargo(int cargoIndex, string hardpointId);
        bool RequestJettisonCargo(int cargoIndex);
        bool RequestJettisonMounted(string hardpointId);
        bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask);
        bool RequestToggleChainFireGroup(int groupIndex);
        bool RequestAutoAssignWeaponGroups();
        void RequestNewMatch(int seed, ArenaMapKind mapKind);
        bool SetLobbyReady(bool ready) => false;
        bool RequestLobbyConfig(int seed, ArenaMapKind mapKind) => RequestLobbyConfig(seed, mapKind, LobbyState?.SquadSize ?? 3);
        bool RequestLobbyConfig(int seed, ArenaMapKind mapKind, byte squadSize) => false;
        bool RequestLobbySquad(byte targetSquadId) => false;
        bool RequestLobbyStart() => false;
        bool RequestSetWeatherMode(WeatherMode mode) => false;
        bool RequestSetEnvironment(WeatherMode weatherMode, TimeOfDayMode timeOfDayMode) => RequestSetWeatherMode(weatherMode);

        (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha);
        (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha);
        bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel);
        bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap);
        int CameraDroneCapacity => 0;
        int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest) => 0;
        ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation);
        ClientRayHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation) => CastWorldRayClosest(origin, translation);
    }
}
