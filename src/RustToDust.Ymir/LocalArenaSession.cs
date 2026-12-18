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
        private WeatherMode _configuredWeatherMode = WeatherMode.Clear;
        private TimeOfDayMode _configuredTimeOfDayMode = TimeOfDayMode.Day;
        private WeatherState? _latestLiveWeather;
        private bool _constructingSession;

        public LocalArenaSession(
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            string? callsign = null,
            bool skipInitialDrop = false,
            byte squadSize = 1,
            BotDifficultyTier botTier = BotDifficultyTier.Mixed,
            CosmeticLoadout? localCosmetics = null,
            bool startInLobby = false,
            WeatherMode weatherMode = WeatherMode.Clear,
            TimeOfDayMode timeOfDayMode = TimeOfDayMode.Day)
        {
            _botTier = botTier;
            _localCosmetics = CosmeticCatalog.Sanitize(localCosmetics);
            (_configuredWeatherMode, _configuredTimeOfDayMode) = WeatherPresets.NormalizeEnvironment(weatherMode, timeOfDayMode);
            _constructingSession = true;
            try
            {
                Inner = new ArenaSession(
                    seed,
                    mapKind,
                    slot0Human: true,
                    skipInitialDrop: skipInitialDrop,
                    startInLobby: startInLobby,
                    squadSize: squadSize,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, squadSize, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id),
                    buildNavigation: !startInLobby)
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
            InitializeLobbyAndWeather();
        }

        private void InitializeLobbyAndWeather()
        {
            if (Inner.State.Lobby is { } lobby)
            {
                lobby.HostSlotId = 0;
                lobby.MinHumansToAutoStart = 1;
                lobby.SelectedMap = Inner.State.MapKind;
                lobby.SelectedSeed = Inner.State.Seed;
                lobby.SquadSize = Inner.State.SquadSize;
                lobby.SelectedWeatherMode = _configuredWeatherMode;
                lobby.SelectedTimeOfDayMode = _configuredTimeOfDayMode;
                for (int i = 0; i < Inner.State.Contenders.Count && i < lobby.Slots.Length; i++)
                {
                    var c = Inner.State.Contenders[i];
                    lobby.Slots[i].IsHuman = c.IsHuman;
                    lobby.Slots[i].Callsign = c.Name;
                    lobby.Slots[i].IsReady = false;
                    lobby.Slots[i].SquadId = c.SquadId;
                }
            }
            WeatherState resolved = WeatherPresets.Resolve(
                _configuredWeatherMode,
                _configuredTimeOfDayMode,
                Inner.State.MapKind,
                _latestLiveWeather);
            Inner.State.SetWeather(resolved);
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

        public LobbySnapshotDto? LobbyState
        {
            get
            {
                if (Inner.State.Phase != MatchPhase.Lobby || Inner.State.Lobby is not { } lobby)
                {
                    return null;
                }

                var dto = new LobbySnapshotDto
                {
                    HostSlotId = lobby.HostSlotId ?? 0,
                    MinHumansToAutoStart = lobby.MinHumansToAutoStart,
                    CountdownSeconds = lobby.CountdownSeconds,
                    ForceLaunched = lobby.ForceLaunched,
                    SelectedMap = (byte)lobby.SelectedMap,
                    SelectedSeed = lobby.SelectedSeed,
                    SquadSize = lobby.SquadSize,
                    SelectedWeatherMode = (byte)_configuredWeatherMode,
                    SelectedTimeOfDayMode = (byte)_configuredTimeOfDayMode,
                    Weather = Inner.State.Weather.Clone(),
                    Slots = new List<LobbySlotDto>(lobby.Slots.Length)
                };
                for (int i = 0; i < lobby.Slots.Length; i++)
                {
                    var s = lobby.Slots[i];
                    ulong packedCosmetics = s.IsHuman && s.SlotId >= 0 && s.SlotId < Inner.State.Contenders.Count
                        ? CosmeticCatalog.PackWire(Inner.State.Contenders[s.SlotId].Cosmetics)
                        : 0UL;
                    dto.Slots.Add(new LobbySlotDto
                    {
                        SlotId = s.SlotId,
                        Callsign = s.Callsign,
                        IsHuman = s.IsHuman,
                        IsReady = s.IsReady,
                        SquadId = s.SquadId,
                        PackedCosmetics = packedCosmetics
                    });
                }
                return dto;
            }
        }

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

        public void SeedLiveWeatherObservation(WeatherState liveWeather)
        {
            ArgumentNullException.ThrowIfNull(liveWeather);
            WeatherState copy = liveWeather.Clone();
            copy.Sanitize();
            if (copy.Mode == WeatherMode.LiveSion && copy.Source != WeatherSourceKind.FallbackClear)
            {
                _latestLiveWeather = copy;
            }
        }

        public void ApplyAuthoritativeWeather(WeatherState weather)
        {
            ArgumentNullException.ThrowIfNull(weather);
            SeedLiveWeatherObservation(weather);
            Inner.State.SetWeather(weather);
        }

        public bool RequestSetWeatherMode(WeatherMode mode)
        {
            if (!Enum.IsDefined(mode)) return false;
            return RequestSetEnvironment(mode, _configuredTimeOfDayMode);
        }

        public bool RequestSetEnvironment(WeatherMode weatherMode, TimeOfDayMode timeOfDayMode)
        {
            if (!Enum.IsDefined(weatherMode) || !Enum.IsDefined(timeOfDayMode))
            {
                return false;
            }
            (_configuredWeatherMode, _configuredTimeOfDayMode) = WeatherPresets.NormalizeEnvironment(weatherMode, timeOfDayMode);
            WeatherState resolved = WeatherPresets.Resolve(
                _configuredWeatherMode,
                _configuredTimeOfDayMode,
                Inner.State.MapKind,
                _latestLiveWeather);
            Inner.State.SetWeather(resolved);
            if (Inner.State.Lobby is { } lobby)
            {
                lobby.SelectedWeatherMode = _configuredWeatherMode;
                lobby.SelectedTimeOfDayMode = _configuredTimeOfDayMode;
            }
            _pendingEvents.Add(new WeatherUpdatedEvent { Weather = Inner.State.Weather.Clone() });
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
            InitializeLobbyAndWeather();
        }

        public bool SetLobbyReady(bool ready) => false;

        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind) =>
            RequestLobbyConfig(seed, mapKind, Inner.State.SquadSize);

        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind, byte squadSize)
        {
            if (Inner.State.Phase != MatchPhase.Lobby)
            {
                return false;
            }
            byte clampedSquad = (byte)Math.Clamp((int)squadSize, 1, 4);
            if (seed == Inner.State.Seed && mapKind == Inner.State.MapKind && clampedSquad == Inner.State.SquadSize)
            {
                return true;
            }

            string? name = LocalContender.Name;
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
                    startInLobby: true,
                    squadSize: clampedSquad,
                    initialScars: initialScars,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, clampedSquad, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id),
                    buildNavigation: false)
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
            InitializeLobbyAndWeather();
            return true;
        }

        public bool RequestLobbySquad(byte targetSquadId)
        {
            if (Inner.State.Phase != MatchPhase.Lobby || Inner.State.Lobby is not { } lobby)
            {
                return false;
            }
            byte squadSize = (byte)Math.Clamp((int)Inner.State.SquadSize, 1, 4);
            if (squadSize <= 1)
            {
                return false;
            }
            int maxSquads = Math.Max(1, (MatchState.ContenderCount + squadSize - 1) / squadSize);
            byte nextSq = (byte)(targetSquadId % maxSquads);
            lobby.Slots[0].SquadId = nextSq;
            if (Inner.State.Contenders.Count > 0)
            {
                Inner.State.Contenders[0].SquadId = nextSq;
            }
            return true;
        }

        public bool RequestLobbyStart()
        {
            if (Inner.State.Phase != MatchPhase.Lobby)
            {
                return false;
            }
            bool started = Inner.StartFromLobby();
            if (started)
            {
                Inner.DrainStepEvents(_pendingEvents);
            }
            return started;
        }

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
