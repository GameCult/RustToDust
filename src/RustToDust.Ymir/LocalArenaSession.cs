using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.Ymir
{
    public sealed class LocalArenaSession : IClientArenaSession
    {
        private readonly List<ISimEvent> _pendingEvents = new();
        private readonly Dictionary<ArenaMapKind, ArenaScarLedgerSnapshot> _scarsByMap = new();
        private readonly BotDifficultyTier _botTier;
        private readonly string[] _assignedBotIds = new string[MatchState.ContenderCount];
        private CosmeticLoadout _localCosmetics = CosmeticLoadout.Default;
        private bool _constructingSession;

        public LocalArenaSession(
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            string? callsign = null,
            bool skipInitialDrop = false,
            byte squadSize = 1,
            BotDifficultyTier botTier = BotDifficultyTier.Mixed,
            CosmeticLoadout? localCosmetics = null)
        {
            _botTier = botTier;
            _localCosmetics = CosmeticCatalog.Sanitize(localCosmetics);
            _constructingSession = true;
            try
            {
                Inner = new ArenaSession(
                    seed,
                    mapKind,
                    slot0Human: true,
                    skipInitialDrop: skipInitialDrop,
                    squadSize: squadSize,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, squadSize, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id))
                {
                    EnableNetworkPvs = false
                };
            }
            finally
            {
                _constructingSession = false;
            }
            if (!string.IsNullOrWhiteSpace(callsign))
            {
                Inner.SetHumanSlot(0, true, callsign);
            }
            Inner.State.Contenders[0].Cosmetics = _localCosmetics;
        }

        public void SetLocalCosmetics(CosmeticLoadout? cosmetics)
        {
            _localCosmetics = CosmeticCatalog.Sanitize(cosmetics);
            if (Inner.State.Contenders.Count > 0)
            {
                Inner.State.Contenders[0].Cosmetics = _localCosmetics;
            }
        }

        public BotDifficultyTier BotTier => _botTier;
        public IReadOnlyList<string> AssignedBotIds => _assignedBotIds;

        private IBotBrain CreateSlotBrain(int seed, int slot, byte squadSize, BotDifficultyTier tier)
        {
            string? contenderCallsign = !_constructingSession &&
                                        Inner is { } session &&
                                        (uint)slot < (uint)session.State.Contenders.Count
                ? session.State.Contenders[slot].Name
                : null;
            IBotBrain brain = LiveBotRoster.CreateBrainForSlot(seed, slot, squadSize, tier, contenderCallsign);
            if ((uint)slot < (uint)_assignedBotIds.Length)
            {
                _assignedBotIds[slot] = brain.Id;
            }
            return brain;
        }

        public ArenaSession Inner { get; private set; }
        public MatchState ViewState => Inner.State;
        public int LocalContenderId => 0;
        public ContenderState LocalContender => Inner.State.Contenders[0];
        public TargetLockState LocalTargetLock => LocalContender.TargetLock;

        public ClientMatchOutcome LocalOutcome =>
            Inner.State.Phase == MatchPhase.Lobby
                ? ClientMatchOutcome.Active
                : Inner.State.Phase == MatchPhase.Active
                    ? ((LocalContender.Alive || LocalContender.WaitingForRespawn) ? ClientMatchOutcome.Active : ClientMatchOutcome.Defeat)
                    : ((Inner.State.WinnerContenderId == LocalContenderId ||
                        (Inner.State.WinnerContenderId.HasValue && Inner.State.AreAllies(LocalContenderId, Inner.State.WinnerContenderId.Value)))
                        ? ClientMatchOutcome.Victory
                        : ClientMatchOutcome.Defeat);

        public int LocalDetectedByCount =>
            Inner.State.TryGetObserverState(LocalContenderId, out var obs) && obs is not null ? obs.DetectedByCount : 0;

        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem)
        {
            if (Inner.State.TryGetObserverState(LocalContenderId, out var obs) && obs is not null)
            {
                return obs.TryGetContenderContact(contenderId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem)
        {
            if (Inner.State.TryGetObserverState(LocalContenderId, out var obs) && obs is not null)
            {
                return obs.TryGetSpectatorContact(spectatorId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public NetworkStatusSnapshot ConnectionStatus =>
            new(NetworkMode.Solo, Connected: true, PingMs: 0, ConnectedHumans: 1, MaxHumans: 1, StateLabel: "SOLO");

        public IReadOnlyList<OrbitalPod> ActivePods => Inner.State.OrbitalDrop.ActivePods;
        public DropWaveState DropWaveState => Inner.State.OrbitalDrop.WaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => Inner.State.PodEvents;
        public LobbySnapshotDto? LobbyState => null;

        public bool IsContenderVisible(int contenderId) => true;
        public bool IsSpectatorVisible(int spectatorId) => true;

        public void BeginRenderFrame(double dt, float physicsAlpha)
        {
        }

        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick)
        {
            if (!isPhysicsTick)
            {
                return;
            }
            Inner.SetHumanInput(0, input);
            Inner.Step();
            Inner.DrainStepEvents(_pendingEvents);
            if (_pendingEvents.Count > 4096)
            {
                _pendingEvents.RemoveRange(0, _pendingEvents.Count - 4096);
            }
        }

        public void DrainSimEvents(List<ISimEvent> dest)
        {
            if (_pendingEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_pendingEvents);
            _pendingEvents.Clear();
        }

        public bool RequestEquipCargo(int cargoIndex, string hardpointId)
        {
            bool ok = Inner.TryEquipCargo(0, cargoIndex, hardpointId);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public bool RequestJettisonCargo(int cargoIndex)
        {
            bool ok = Inner.TryJettisonModule(0, isMounted: false, cargoIndex, null);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public bool RequestJettisonMounted(string hardpointId)
        {
            bool ok = Inner.TryJettisonModule(0, isMounted: true, -1, hardpointId);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask)
        {
            bool ok = Inner.SetWeaponGroupMask(0, hardpointId, groupMask);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public bool RequestToggleChainFireGroup(int groupIndex)
        {
            bool ok = Inner.ToggleChainFireGroup(0, groupIndex);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public bool RequestAutoAssignWeaponGroups()
        {
            bool ok = Inner.AutoAssignWeaponGroups(0);
            if (ok)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return ok;
        }

        public void RepairArenaScars()
        {
            Inner.RepairArenaScars();
            _scarsByMap.Remove(Inner.State.MapKind);
        }

        public void ApplyAuthoritativeWeather(WeatherState weather)
        {
            ArgumentNullException.ThrowIfNull(weather);
            Inner.State.SetWeather(weather);
        }

        public bool RequestSetWeatherMode(WeatherMode mode)
        {
            Inner.State.SetWeather(WeatherPresets.ForMode(mode, Inner.State.MapKind));
            return true;
        }

        public void RequestNewMatch(int seed, ArenaMapKind mapKind)
        {
            string? name = LocalContender.Name;
            byte squadSize = Inner.State.SquadSize;
            _scarsByMap[Inner.State.MapKind] = Inner.State.ScarLedger.ToSnapshot();
            _scarsByMap.TryGetValue(mapKind, out var initialScars);
            _pendingEvents.Clear();
            Inner.Dispose();
            _constructingSession = true;
            try
            {
                Inner = new ArenaSession(
                    seed,
                    mapKind,
                    slot0Human: true,
                    squadSize: squadSize,
                    initialScars: initialScars,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, squadSize, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id))
                {
                    EnableNetworkPvs = false
                };
            }
            finally
            {
                _constructingSession = false;
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                Inner.SetHumanSlot(0, true, name);
            }
            Inner.State.Contenders[0].Cosmetics = _localCosmetics;
        }

        public bool SetLobbyReady(bool ready) => false;
        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind) => false;
        public bool RequestLobbyStart() => false;

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) =>
            Inner.GetInterpolatedContenderPose(contenderId, alpha);

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) =>
            Inner.GetInterpolatedSpectatorPose(spectatorId, alpha);

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel) =>
            Inner.TryGetInterpolatedPodPose(podId, alpha, out pos, out rot, out vel);

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap) =>
            Inner.TrySampleInterpolatedWalkerPose(isContender, id, alpha, out snap);

        public int CameraDroneCapacity => Inner.State.CameraDrones?.Count ?? 0;

        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest) =>
            Inner.State.CameraDrones?.SampleRenderStates(alpha, dest) ?? 0;

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = Inner.CastWorldRayClosest(origin, translation);
            return new ClientRayHit(
                hit.Hit,
                hit.StableId,
                new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z),
                new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z),
                hit.Fraction);
        }

        public ClientRayHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            var hit = Inner.CastStaticWorldRayClosest(origin, translation);
            return new ClientRayHit(
                hit.Hit,
                hit.StableId,
                new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z),
                new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z),
                hit.Fraction);
        }

        public void Dispose()
        {
            Inner.Dispose();
        }
    }
}
