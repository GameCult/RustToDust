using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;

namespace RustToDust.Net
{
    public sealed class ServerMatchHost : IDisposable
    {
        public const ushort ProtocolVersion = 14;
        public const long IdleTimeoutMs = 15000;
        public const int DefaultLoadBarrierTimeoutMs = 18_000;
        private const long RejectOrLeaveLingerMs = 150;
        public const int DroneNearLiveCount = 36;
        public const int DroneFarMinChunkCount = 4;
        public const int DroneFarMaxChunkSize = 57; // 14 + 57 * 14 = 812 B <= 1152 B QUIC datagram MTU; at 240 drones -> 4 chunks x 51 (728 B), at 320 drones -> 5 chunks x 57 (812 B)

        private sealed class PeerSessionEntry
        {
            public readonly QuicConnection Connection;
            public readonly string EndpointKey;
            public QuicStream? SchemaStream;
            public long? CloseAtTick64;
            public string? CloseReason;

            public PeerSessionEntry(QuicConnection connection)
            {
                Connection = connection;
                EndpointKey = $"quic:{connection.ConnectionId}";
            }
        }

        private readonly record struct InboundSchemaItem(PeerSessionEntry Session, QuicStream Stream, byte[] Frame);

        private sealed class ConnectedPeer
        {
            public uint PeerId;
            public PeerSessionEntry Session = null!;
            public QuicPeerId RemotePeerId;
            public string EndpointKey = string.Empty;
            public Guid ReconnectToken;
            public int AssignedContenderId;
            public string Callsign = string.Empty;
            public string? VerifiedAccountId;
            public IReadOnlySet<ushort> VerifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
            public CosmeticLoadout RequestedCosmetics = CosmeticLoadout.Default;
            public CosmeticLoadout ApprovedCosmetics = CosmeticLoadout.Default;
            public long LastHeardUtcMs;
            public uint LastAcceptedInputSeq;
            public uint LastEchoSendMs;
            public ushort LastInteractSeq;
            public byte LastTargetOpSeq;
            public byte LastUseRepairSeq;
            public uint LastJettisonCmdSeq;
            public long JettisonWindowStartUtcMs;
            public int JettisonWindowCount;
            public bool Active = true;
            public readonly EntityPvsTracker[] ContenderTrackers = new EntityPvsTracker[MatchState.ContenderCount];
            public readonly EntityPvsTracker[] SpectatorTrackers = new EntityPvsTracker[SpectatorRing.DefaultSpectatorCount];
            public readonly HashSet<int> SentDropIds = new();
            public readonly HashSet<int> SentPodIds = new();
            public readonly HashSet<int> SentOrdnanceIds = new();
            public readonly HashSet<int> SentTerrainStampIndices = new();
            public readonly int[,] SentTileVersions = new int[16, 16];
            public readonly Dictionary<ushort, (ulong CollapsedMask, ulong DamagedMask)> SentBuildingStates = new();
            public readonly Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)> SentWallCells = new();
            public readonly Dictionary<ushort, byte> SentTreeStates = new();
            public readonly Dictionary<ushort, byte> SentFloodlightStates = new();
            public readonly Dictionary<ushort, byte> SentCuratedPropStates = new();
            public readonly ushort[] DroneSortIds = new ushort[CameraDroneSwarm.MaxCapacity];
            public readonly float[] DroneSortKeys = new float[CameraDroneSwarm.MaxCapacity];
            public readonly ushort[] DroneFarIds = new ushort[CameraDroneSwarm.MaxCapacity];
            public readonly bool[] DroneInNearSet = new bool[CameraDroneSwarm.MaxCapacity];
            public byte DroneFarChunkCursor;
            public int LastSentDeathRecapVersion;
            public int LastSentCombatStatsVersion;
            public float LastSentCombatStatsTime = -10f;
            public uint LoadedMatchGeneration;
        }

        private struct EntityPvsTracker
        {
            public bool InPvs;
            public bool SnapNext;
            public int AckedLoadoutVersion;
            public int AckedDamageVersion;
            public ContenderLifecycle LastLifecycle;
        }

        private readonly QuicRuntime _runtime;
        private readonly QuicRpkIdentity _identity;
        private readonly QuicEndpoint _endpoint;
        private readonly Socket? _pingSocket;
        private readonly CancellationTokenSource _transportCts = new();
        private readonly Task _acceptLoopTask;
        private readonly ConcurrentQueue<PeerSessionEntry> _acceptedQueue = new();
        private readonly ConcurrentQueue<PeerSessionEntry> _disconnectedQueue = new();
        private readonly ConcurrentQueue<InboundSchemaItem> _inboundSchemaQueue = new();
        private readonly Dictionary<ulong, PeerSessionEntry> _activeSessions = new();
        private readonly List<PeerSessionEntry> _lingeringCloses = new();
        private readonly Dictionary<string, ConnectedPeer> _peersByEndpoint = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, (int SlotId, string Callsign)> _reconnectTokens = new();
        private readonly List<ISimEvent> _stepEvents = new();
        private readonly List<ISimEvent> _pendingGlobalEvents = new();
        private readonly List<ISimEvent> _hostPendingEvents = new();
        private readonly List<TerrainStampEvent> _terrainStampHistory = new();
        private readonly List<int>[,] _tileStampHistory = new List<int>[16, 16];
        private readonly Dictionary<ushort, BuildingFractureEvent> _buildingChangeHistory = new();
        private readonly HashSet<ushort>[,] _tileBuildingChanges = new HashSet<ushort>[16, 16];
        private readonly Dictionary<WallCellKey, (WallBreachEvent Event, uint UpdatedTick)> _wallCellHistory = new();
        private readonly HashSet<WallCellKey>[,] _tileWallCells = new HashSet<WallCellKey>[16, 16];
        private readonly Dictionary<ushort, TreeStateEvent> _treeChangeHistory = new();
        private readonly HashSet<ushort>[,] _tileTreeChanges = new HashSet<ushort>[16, 16];
        private readonly Dictionary<ushort, FloodlightStateEvent> _floodlightChangeHistory = new();
        private readonly HashSet<ushort>[,] _tileFloodlightChanges = new HashSet<ushort>[16, 16];
        private readonly Dictionary<ushort, CuratedPropStateEvent> _curatedPropChangeHistory = new();
        private readonly HashSet<ushort>[,] _tileCuratedPropChanges = new HashSet<ushort>[16, 16];
        private readonly string? _configuredScarPath;
        private readonly ArenaMapKind _initialMapKind;
        private readonly bool _persistScars;
        private readonly Dictionary<ArenaMapKind, ArenaScarLedgerSnapshot> _inMemoryScarsByMap = new();
        private readonly int _maxHumans;
        private readonly double _autoRestartSec;
        private readonly bool _allowClientReset;
        private readonly int? _hostContenderId;
        private readonly string _serverName;
        private readonly int _minHumansToStart;
        private readonly bool _restartToLobby;
        private readonly byte[] _udpPeekBuf = new byte[65535];
        private readonly BotDifficultyTier _botTier;
        private readonly string[] _assignedBotIds = new string[MatchState.ContenderCount];
        private readonly bool _allowAllCosmetics;
        private IReadOnlyDictionary<string, byte[]> _trustedIssuerPublicKeys;
        private readonly byte[] _challengeHmacKey = RandomNumberGenerator.GetBytes(CosmeticEntitlementVerifier.ChallengeHmacKeyLength);

        private ArenaSession _session;
        private byte _squadSize;
        private string _hostCallsign = "Host";
        private CosmeticLoadout _hostRequestedCosmetics = CosmeticLoadout.Default;
        private CosmeticLoadout _hostApprovedCosmetics = CosmeticLoadout.Default;
        private IReadOnlySet<ushort> _hostVerifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
        private uint _matchGeneration = 1;
        private uint _simTick;
        private uint _barrierStepTick;
        private uint _snapshotSeq;
        private uint _droneSnapshotSeq;
        private ulong _eventBatchSeq = 1;
        private uint _nextPeerId = 1;
        private long _packetsDropped;
        private long _bytesSent;
        private long _bytesReceived;
        private long _datagramsSent;
        private long _datagramsReceived;
        private long _datagramsDroppedOversize;
        private float _roundCompletedElapsed;
        private int _lastBroadcastCountdownSec = -1;
        private uint _lastScarSaveTick;
        private readonly object _scarFlushGate = new();
        private readonly List<(string Path, ArenaScarLedgerSnapshot Snapshot)> _pendingScarWrites = new();
        private Task? _scarFlushTask;
        private int _debugLastScarSaveThreadId;
        internal Func<string>? DebugSionAssetFingerprintOverride { get; set; }
        internal int DebugLastScarSaveThreadId => Volatile.Read(ref _debugLastScarSaveThreadId);
        private WeatherMode _configuredWeatherMode = WeatherMode.Clear;
        private TimeOfDayMode _configuredTimeOfDayMode = TimeOfDayMode.Day;
        private long _lastSolarClockRefreshUtcMs;
        private SionLiveWeatherProvider? _liveWeatherProvider;
        private bool _ownsLiveWeatherProvider;
        private readonly bool _randomizeRestartSeed;
        private readonly int _loadBarrierTimeoutMs;
        private bool _loadBarrierActive;
        private long _loadBarrierStartUtcMs;
        private uint _hostLoadedMatchGeneration;
        private bool _forceCoreSnapshot;
        private bool _disposed;

        public ServerMatchHost(
            IPAddress bindAddress,
            int port,
            int seed = 42,
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            int maxHumans = MatchState.ContenderCount,
            double autoRestartSec = 8.0,
            bool allowClientReset = false,
            int? hostContenderId = null,
            bool startInLobby = false,
            string serverName = "Rust to Dust",
            int minHumansToStart = 1,
            bool restartToLobby = false,
            byte squadSize = 1,
            string? scarFilePath = null,
            bool persistScars = false,
            bool repairScarsOnStart = false,
            BotDifficultyTier botTier = BotDifficultyTier.Mixed,
            bool allowAllCosmetics = false,
            IReadOnlyDictionary<string, byte[]>? trustedIssuerPublicKeys = null,
            CosmeticLoadout? hostCosmetics = null,
            bool randomizeRestartSeed = false,
            byte[]? rpkSeed = null,
            int? pingPort = null,
            QuicTrustPolicy? clientTrust = null,
            int loadBarrierTimeoutMs = DefaultLoadBarrierTimeoutMs,
            bool deferHostLoadedAck = false)
        {
            _randomizeRestartSeed = randomizeRestartSeed;
            _loadBarrierTimeoutMs = Math.Max(0, loadBarrierTimeoutMs);
            DeferHostLoadedAck = deferHostLoadedAck;
            _botTier = botTier;
            _allowAllCosmetics = allowAllCosmetics;
            _trustedIssuerPublicKeys = CopyTrustedIssuerKeys(trustedIssuerPublicKeys ?? CosmeticTrustedKeys.DefaultKeys);
            _maxHumans = Math.Clamp(maxHumans, 1, MatchState.ContenderCount);
            _autoRestartSec = autoRestartSec;
            _allowClientReset = allowClientReset;
            _hostContenderId = hostContenderId;
            _serverName = string.IsNullOrWhiteSpace(serverName) ? "Rust to Dust" : serverName.Trim();
            _minHumansToStart = Math.Clamp(minHumansToStart, 1, _maxHumans);
            _restartToLobby = restartToLobby;
            _squadSize = (byte)Math.Clamp((int)squadSize, 1, 4);
            _persistScars = persistScars;
            _configuredScarPath = scarFilePath;
            _initialMapKind = mapKind;
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileStampHistory[tx, tz] = new List<int>(4);
                    _tileBuildingChanges[tx, tz] = new HashSet<ushort>();
                    _tileWallCells[tx, tz] = new HashSet<WallCellKey>();
                    _tileTreeChanges[tx, tz] = new HashSet<ushort>();
                    _tileFloodlightChanges[tx, tz] = new HashSet<ushort>();
                    _tileCuratedPropChanges[tx, tz] = new HashSet<ushort>();
                }
            }

            _identity = rpkSeed is { Length: > 0 }
                ? QuicRpkIdentity.FromSeed(rpkSeed)
                : QuicRpkIdentity.Generate();
            _runtime = new QuicRuntime();
            try
            {
                _endpoint = QuicEndpoint.BindServer(
                    _runtime,
                    new IPEndPoint(bindAddress, port),
                    _identity,
                    clientTrust ?? QuicTrustPolicy.AllowAnyRpkInsecureOptIn());
                BoundPort = _endpoint.BoundPort;

                int resolvedPingPort = pingPort ?? (port == 0 ? 0 : (port < 65535 ? port + 1 : 0));
                if (resolvedPingPort >= 0)
                {
                    _pingSocket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                    {
                        Blocking = false
                    };
                    _pingSocket.Bind(new IPEndPoint(bindAddress, resolvedPingPort));
                    PingPort = ((IPEndPoint)_pingSocket.LocalEndPoint!).Port;
                }
            }
            catch
            {
                _pingSocket?.Dispose();
                _endpoint?.Dispose();
                _runtime.Dispose();
                _identity.Dispose();
                throw;
            }

            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_transportCts.Token));

            ArenaScarLedgerSnapshot? initialScars = null;
            string? initScarPath = _persistScars ? ResolveScarFilePath(_configuredScarPath, _initialMapKind, mapKind) : null;
            if (_persistScars && initScarPath is not null)
            {
                string fp = GetAssetFingerprint(seed, mapKind);
                if (repairScarsOnStart)
                {
                    var emptySnap = new ArenaScarLedgerSnapshot { AssetFingerprint = fp };
                    ArenaScarLedgerStore.Save(initScarPath, emptySnap);
                }
                else
                {
                    initialScars = ArenaScarLedgerStore.Load(initScarPath, fp);
                }
            }

            _constructingSession = true;
            try
            {
                _session = new ArenaSession(
                    seed,
                    mapKind,
                    slot0Human: hostContenderId == 0,
                    startInLobby: startInLobby,
                    squadSize: _squadSize,
                    initialScars: initialScars,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, _squadSize, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id));
            }
            finally
            {
                _constructingSession = false;
            }
            if (hostContenderId.HasValue)
            {
                _session.SetHumanSlot(hostContenderId.Value, true, "Host");
                SetHostCosmeticsInternal(hostCosmetics, broadcastLobby: false);
            }
            ApplyConfiguredWeatherToSession(emitEvent: false);
            InitLobbyMetadata(_session);
        }

        private static IReadOnlyDictionary<string, byte[]> CopyTrustedIssuerKeys(IReadOnlyDictionary<string, byte[]> source)
        {
            var copy = new Dictionary<string, byte[]>(source.Count, StringComparer.Ordinal);
            foreach (var kv in source)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is { Length: CosmeticEntitlementVerifier.PublicKeyLength })
                {
                    byte[] keyBytes = new byte[CosmeticEntitlementVerifier.PublicKeyLength];
                    Buffer.BlockCopy(kv.Value, 0, keyBytes, 0, CosmeticEntitlementVerifier.PublicKeyLength);
                    copy[kv.Key.Trim()] = keyBytes;
                }
            }
            return copy;
        }

        public WeatherMode ConfiguredWeatherMode => _configuredWeatherMode;
        public TimeOfDayMode ConfiguredTimeOfDayMode => _configuredTimeOfDayMode;

        public void AttachLiveWeatherProvider(SionLiveWeatherProvider provider, bool takeOwnership = false)
        {
            ArgumentNullException.ThrowIfNull(provider);
            if (_ownsLiveWeatherProvider)
            {
                _liveWeatherProvider?.Dispose();
            }
            _liveWeatherProvider = provider;
            _ownsLiveWeatherProvider = takeOwnership;
            if (_configuredWeatherMode == WeatherMode.LiveSion &&
                _session.State.MapKind == ArenaMapKind.Sion &&
                provider.LatestWeather is { } latest)
            {
                WeatherState resolved = WeatherPresets.Resolve(
                    _configuredWeatherMode,
                    _configuredTimeOfDayMode,
                    _session.State.MapKind,
                    latest);
                ApplyAuthoritativeWeather(resolved, emitEvent: true);
            }
        }

        public bool SetWeatherMode(WeatherMode mode, WeatherState? explicitWeather = null)
        {
            if (!Enum.IsDefined(mode))
            {
                return false;
            }
            _configuredWeatherMode = mode;
            _lastSolarClockRefreshUtcMs = 0;
            if (mode == WeatherMode.NightClear)
            {
                _configuredTimeOfDayMode = TimeOfDayMode.Night;
            }
            else if (mode == WeatherMode.GoldenHour)
            {
                _configuredTimeOfDayMode = TimeOfDayMode.GoldenHour;
            }
            if (explicitWeather is not null)
            {
                ApplyAuthoritativeWeather(explicitWeather, emitEvent: true);
            }
            else
            {
                ApplyConfiguredWeatherToSession(emitEvent: true);
            }
            return true;
        }

        public bool SetEnvironment(WeatherMode weatherMode, TimeOfDayMode timeOfDayMode, WeatherState? explicitWeather = null)
        {
            if (!Enum.IsDefined(weatherMode) || !Enum.IsDefined(timeOfDayMode))
            {
                return false;
            }
            (_configuredWeatherMode, _configuredTimeOfDayMode) = WeatherPresets.NormalizeEnvironment(weatherMode, timeOfDayMode);
            _lastSolarClockRefreshUtcMs = 0;
            if (explicitWeather is not null)
            {
                ApplyAuthoritativeWeather(explicitWeather, emitEvent: true);
            }
            else
            {
                ApplyConfiguredWeatherToSession(emitEvent: true);
            }
            return true;
        }

        public void ApplyAuthoritativeWeather(WeatherState weather, bool emitEvent = true)
        {
            ArgumentNullException.ThrowIfNull(weather);
            _session.State.SetWeather(weather);
            if (_session.State.Lobby is { } lobby)
            {
                lobby.SelectedWeatherMode = _configuredWeatherMode;
                lobby.SelectedTimeOfDayMode = _configuredTimeOfDayMode;
                BroadcastLobbySnapshot();
            }
            if (emitEvent)
            {
                _pendingGlobalEvents.Add(new WeatherUpdatedEvent { Weather = _session.State.Weather.Clone() });
            }
        }

        private void ApplyConfiguredWeatherToSession(bool emitEvent)
        {
            WeatherState next = WeatherPresets.Resolve(
                _configuredWeatherMode,
                _configuredTimeOfDayMode,
                _session.State.MapKind,
                _liveWeatherProvider?.LatestWeather);
            ApplyAuthoritativeWeather(next, emitEvent: emitEvent);
        }

        private bool _constructingSession;

        public BotDifficultyTier BotTier => _botTier;
        public IReadOnlyList<string> AssignedBotIds => _assignedBotIds;

        private IBotBrain CreateSlotBrain(int seed, int slot, byte squadSize, BotDifficultyTier tier)
        {
            string? contenderCallsign = !_constructingSession &&
                                        _session is { } session &&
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
        public int BoundPort { get; }
        public int PingPort { get; }
        public QuicPeerId LocalPeerId => _identity.PeerId;
        public ArenaSession Session => _session;
        public uint MatchGeneration => _matchGeneration;
        public uint SimTick => _simTick;
        public string ServerName => _serverName;
        public int MaxHumans => _maxHumans;
        public int ConnectedHumanCount => _peersByEndpoint.Count + (_hostContenderId.HasValue ? 1 : 0);
        internal int RemotePeerCount => _peersByEndpoint.Count;
        public bool DeferHostLoadedAck { get; set; }
        public bool IsAwaitingLoadBarrier => _loadBarrierActive;

        public void NotifyHostClientLoaded() => NotifyHostClientLoaded(_matchGeneration);

        public void NotifyHostClientLoaded(uint matchGeneration)
        {
            if (!_hostContenderId.HasValue) return;
            if (matchGeneration == _matchGeneration || matchGeneration == 0)
            {
                _hostLoadedMatchGeneration = _matchGeneration;
                TryReleaseLoadBarrier(0, allowTimeout: false);
            }
        }

        internal bool PollIncomingAndHasInputSeq(long nowUtcMs, int contenderId, uint minInputSeq)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PollIncoming(nowUtcMs);
            foreach (var peer in _peersByEndpoint.Values)
            {
                if (peer.Active && peer.AssignedContenderId == contenderId)
                {
                    return peer.LastAcceptedInputSeq >= minInputSeq;
                }
            }
            return false;
        }
        public bool AllowAllCosmetics => _allowAllCosmetics;
        public int TrustedIssuerKeyCount => Volatile.Read(ref _trustedIssuerPublicKeys).Count;

        public void UpdateTrustedIssuerKeys(IReadOnlyDictionary<string, byte[]>? keys)
        {
            IReadOnlyDictionary<string, byte[]> snapshot = CopyTrustedIssuerKeys(keys ?? CosmeticTrustedKeys.DefaultKeys);
            Volatile.Write(ref _trustedIssuerPublicKeys, snapshot);
            LogMessage?.Invoke($"[tick {_simTick}] Updated cosmetic trusted issuer keys (count={snapshot.Count}).");
        }
        public CosmeticLoadout HostApprovedCosmetics => _hostApprovedCosmetics;
        public bool AcceptingJoin => ConnectedHumanCount < _maxHumans && (_session.State.Phase == MatchPhase.Lobby || _session.State.Phase == MatchPhase.Active);
        public long TransportPacketsDropped => Interlocked.Read(ref _packetsDropped);
        public QuicTransportStatsSnapshot TransportStats => new(
            Interlocked.Read(ref _packetsDropped),
            _activeSessions.Count,
            Interlocked.Read(ref _bytesSent),
            Interlocked.Read(ref _bytesReceived),
            Interlocked.Read(ref _datagramsSent),
            Interlocked.Read(ref _datagramsReceived),
            Interlocked.Read(ref _datagramsDroppedOversize));
        public LobbyState? Lobby => _session.State.Lobby;
        public event Action<string>? LogMessage;

        public void SetHostInput(in PlayerInput input)
        {
            if (_hostContenderId.HasValue)
            {
                _session.SetHumanInput(_hostContenderId.Value, input);
            }
        }

        /// <summary>
        /// Authoritative setter for the local listen-host contender's cosmetics.
        /// Applies policy (<see cref="AllowAllCosmetics"/> vs verified SKU set), persists across
        /// <see cref="ResetMatch(int, ArenaMapKind, bool, bool)"/>, bumps <c>LoadoutVersion</c>, and refreshes lobby state.
        /// </summary>
        public void SetHostCosmetics(CosmeticLoadout? cosmetics) =>
            SetHostCosmeticsInternal(cosmetics, broadcastLobby: true);

        private void SetHostCosmeticsInternal(CosmeticLoadout? cosmetics, bool broadcastLobby)
        {
            CosmeticLoadout sanitized = CosmeticCatalog.Sanitize(cosmetics);
            _hostRequestedCosmetics = sanitized;
            _hostApprovedCosmetics = _allowAllCosmetics
                ? sanitized
                : CosmeticEntitlementVerifier.StripToVerified(sanitized, _hostVerifiedSkuIds);

            if (_hostContenderId.HasValue &&
                _hostContenderId.Value >= 0 &&
                _hostContenderId.Value < _session.State.Contenders.Count)
            {
                var c = _session.State.Contenders[_hostContenderId.Value];
                if (!Equals(c.Cosmetics, _hostApprovedCosmetics))
                {
                    c.Cosmetics = _hostApprovedCosmetics;
                    c.LoadoutVersion++;
                }
            }

            if (broadcastLobby && _session.State.Phase == MatchPhase.Lobby)
            {
                BroadcastLobbySnapshot();
            }
        }

        public void DrainHostEvents(List<ISimEvent> dest)
        {
            if (_hostPendingEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_hostPendingEvents);
            _hostPendingEvents.Clear();
        }

        public bool TryEquipHostCargo(int cargoIndex, string hardpointId)
        {
            if (!_hostContenderId.HasValue) return false;
            bool ok = _session.TryEquipCargo(_hostContenderId.Value, cargoIndex, hardpointId);
            if (ok)
            {
                _session.DrainStepEvents(_hostPendingEvents);
            }
            return ok;
        }

        public bool TryJettisonHostModule(bool isMounted, int cargoIndex, string? hardpointId)
        {
            if (!_hostContenderId.HasValue) return false;
            bool ok = _session.TryJettisonModule(_hostContenderId.Value, isMounted, cargoIndex, hardpointId);
            if (ok)
            {
                _session.DrainStepEvents(_hostPendingEvents);
            }
            return ok;
        }

        public bool SetHostWeaponGroupMask(string hardpointId, byte groupMask)
        {
            if (!_hostContenderId.HasValue) return false;
            bool ok = _session.SetWeaponGroupMask(_hostContenderId.Value, hardpointId, groupMask);
            if (ok)
            {
                _session.DrainStepEvents(_hostPendingEvents);
            }
            return ok;
        }

        public bool ToggleHostChainFireGroup(int groupIndex)
        {
            if (!_hostContenderId.HasValue) return false;
            bool ok = _session.ToggleChainFireGroup(_hostContenderId.Value, groupIndex);
            if (ok)
            {
                _session.DrainStepEvents(_hostPendingEvents);
            }
            return ok;
        }

        public bool AutoAssignHostWeaponGroups()
        {
            if (!_hostContenderId.HasValue) return false;
            bool ok = _session.AutoAssignWeaponGroups(_hostContenderId.Value);
            if (ok)
            {
                _session.DrainStepEvents(_hostPendingEvents);
            }
            return ok;
        }

        public void ResetMatch(int seed, ArenaMapKind mapKind) =>
            ResetMatch(seed, mapKind, startInLobby: false);

        public void ResetMatch(int seed, ArenaMapKind mapKind, bool startInLobby) =>
            ResetMatch(seed, mapKind, startInLobby, repairScars: false);

        public void ResetMatch(int seed, ArenaMapKind mapKind, bool startInLobby, bool repairScars)
        {
            if (_hostContenderId.HasValue && _hostContenderId.Value >= 0 && _hostContenderId.Value < _session.State.Contenders.Count)
            {
                _hostCallsign = _session.State.Contenders[_hostContenderId.Value].Name;
            }
            ArenaMapKind prevMapKind = _session.State.MapKind;
            if (repairScars && mapKind == prevMapKind)
            {
                _session.State.RepairArenaScars();
                _inMemoryScarsByMap.Remove(mapKind);
            }
            _inMemoryScarsByMap[prevMapKind] = _session.State.ScarLedger.ToSnapshot();
            FlushScarLedgerIfDirty(waitForCompletion: true);

            ArenaScarLedgerSnapshot? preservedScars = null;
            if (mapKind == prevMapKind)
            {
                preservedScars = _session.State.ScarLedger.ToSnapshot();
            }
            else if (repairScars)
            {
                _inMemoryScarsByMap.Remove(mapKind);
                if (_persistScars)
                {
                    WaitForPendingScarWrites();
                    string targetPath = ResolveScarFilePath(_configuredScarPath, _initialMapKind, mapKind);
                    if (!string.IsNullOrWhiteSpace(targetPath))
                    {
                        var emptySnap = new ArenaScarLedgerSnapshot { AssetFingerprint = GetAssetFingerprint(seed, mapKind) };
                        ArenaScarLedgerStore.Save(targetPath, emptySnap);
                    }
                }
            }
            else
            {
                string expectedFp = GetAssetFingerprint(seed, mapKind);
                if (_inMemoryScarsByMap.TryGetValue(mapKind, out var memScars) &&
                    string.Equals(memScars.AssetFingerprint, expectedFp, StringComparison.Ordinal))
                {
                    preservedScars = memScars;
                }
                else if (_persistScars)
                {
                    WaitForPendingScarWrites();
                    string targetPath = ResolveScarFilePath(_configuredScarPath, _initialMapKind, mapKind);
                    preservedScars = ArenaScarLedgerStore.Load(targetPath, expectedFp);
                }
            }

            byte prevSquadSize = _session.State.SquadSize;
            byte? preservedHostSquadId = (_hostContenderId.HasValue && _hostContenderId.Value >= 0 && _hostContenderId.Value < _session.State.Contenders.Count)
                ? _session.State.Contenders[_hostContenderId.Value].SquadId
                : null;
            Dictionary<string, byte>? preservedPeerSquadIds = null;
            if (_squadSize == prevSquadSize)
            {
                foreach (var peer in _peersByEndpoint.Values)
                {
                    if (!peer.Active) continue;
                    int oldSlot = peer.AssignedContenderId;
                    if (oldSlot >= 0 && oldSlot < _session.State.Contenders.Count)
                    {
                        preservedPeerSquadIds ??= new Dictionary<string, byte>(StringComparer.Ordinal);
                        preservedPeerSquadIds[peer.EndpointKey] = _session.State.Contenders[oldSlot].SquadId;
                    }
                }
            }

            var resetSw = Stopwatch.StartNew();
            _session.Dispose();
            _constructingSession = true;
            try
            {
                _session = new ArenaSession(
                    seed,
                    mapKind,
                    slot0Human: _hostContenderId == 0,
                    startInLobby: startInLobby,
                    squadSize: _squadSize,
                    initialScars: preservedScars,
                    botBrainFactory: slot => CreateSlotBrain(seed, slot, _squadSize, _botTier),
                    spectatorBrainFactory: s => LiveBotRoster.CreateBrainForSpectator(seed, s.Tier, s.Id));
            }
            finally
            {
                _constructingSession = false;
            }
            resetSw.Stop();
            _matchGeneration++;
            _simTick = 0;
            _barrierStepTick = 0;
            _loadBarrierActive = false;
            _loadBarrierStartUtcMs = 0;
            _hostLoadedMatchGeneration = 0;
            _forceCoreSnapshot = false;
            _droneSnapshotSeq = 0;
            _roundCompletedElapsed = 0f;
            _lastBroadcastCountdownSec = -1;
            _terrainStampHistory.Clear();
            ClearTileStampHistory();
            _buildingChangeHistory.Clear();
            ClearTileBuildingChanges();
            _wallCellHistory.Clear();
            ClearTileWallCells();
            _treeChangeHistory.Clear();
            ClearTileTreeChanges();
            _floodlightChangeHistory.Clear();
            ClearTileFloodlightChanges();
            _curatedPropChangeHistory.Clear();
            ClearTileCuratedPropChanges();
            _stepEvents.Clear();
            _hostPendingEvents.Clear();
            _reconnectTokens.Clear();

            if (_hostContenderId.HasValue)
            {
                _session.SetHumanSlot(_hostContenderId.Value, true, _hostCallsign);
                if (_hostContenderId.Value >= 0 && _hostContenderId.Value < _session.State.Contenders.Count)
                {
                    _session.State.Contenders[_hostContenderId.Value].Cosmetics = _hostApprovedCosmetics;
                    if (_squadSize == prevSquadSize && preservedHostSquadId.HasValue)
                    {
                        RestorePreservedSquadId(_hostContenderId.Value, preservedHostSquadId.Value);
                    }
                }
            }
            ApplyConfiguredWeatherToSession(emitEvent: false);

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int slot = peer.AssignedContenderId;
                peer.LastAcceptedInputSeq = 0;
                peer.LastInteractSeq = 0;
                peer.LastTargetOpSeq = 0;
                peer.LastUseRepairSeq = 0;
                peer.LastJettisonCmdSeq = 0;
                peer.JettisonWindowStartUtcMs = 0;
                peer.JettisonWindowCount = 0;
                peer.LastSentDeathRecapVersion = 0;
                peer.LastSentCombatStatsVersion = 0;
                peer.LastSentCombatStatsTime = -10f;
                peer.LoadedMatchGeneration = 0;
                peer.LastHeardUtcMs += resetSw.ElapsedMilliseconds;
                _session.SetHumanSlot(slot, true, peer.Callsign);
                if (slot >= 0 && slot < _session.State.Contenders.Count)
                {
                    _session.State.Contenders[slot].Cosmetics = peer.ApprovedCosmetics;
                    if (preservedPeerSquadIds is not null &&
                        preservedPeerSquadIds.TryGetValue(peer.EndpointKey, out byte savedSquadId))
                    {
                        RestorePreservedSquadId(slot, savedSquadId);
                    }
                }
                _reconnectTokens[peer.ReconnectToken] = (slot, peer.Callsign);
            }

            InitLobbyMetadata(_session);

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int slot = peer.AssignedContenderId;
                InitPeerTrackers(peer);
                var reset = new MatchResetEvent
                {
                    MatchGeneration = _matchGeneration,
                    Seed = seed,
                    MapKind = (byte)mapKind,
                    AssignedContenderId = slot,
                    FullInitialState = BuildInitialMatchStateDto(slot)
                };
                SendSchemaToPeer(peer, new SimEventBatchMsg
                {
                    BatchSeq = _eventBatchSeq++,
                    SimTick = _simTick,
                    SimTime = _session.State.Time,
                    MatchGeneration = _matchGeneration,
                    Events = new List<ISimEvent> { reset }
                });
            }

            if (startInLobby)
            {
                BroadcastLobbySnapshot();
            }
            else if (ConnectedHumanCount > 0)
            {
                BeginLoadBarrier(nowUtcMs: null);
            }
        }

        private void RestorePreservedSquadId(int slot, byte savedSquadId)
        {
            if (slot < 0 || slot >= _session.State.Contenders.Count) return;
            int maxSquads = (MatchState.ContenderCount + _squadSize - 1) / _squadSize;
            if (savedSquadId >= maxSquads || _session.State.Contenders[slot].SquadId == savedSquadId) return;

            byte curSq = _session.State.Contenders[slot].SquadId;
            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                if (i != slot && !_session.State.Contenders[i].IsHuman && _session.State.Contenders[i].SquadId == savedSquadId)
                {
                    _session.State.Contenders[i].SquadId = curSq;
                    break;
                }
            }
            _session.State.Contenders[slot].SquadId = savedSquadId;
        }

        private void BeginLoadBarrier(long? nowUtcMs)
        {
            if (_session.State.Phase != MatchPhase.Active)
            {
                _loadBarrierActive = false;
                _loadBarrierStartUtcMs = 0;
                return;
            }
            _loadBarrierActive = true;
            _loadBarrierStartUtcMs = nowUtcMs ?? long.MinValue;
            _forceCoreSnapshot = true;
            TryReleaseLoadBarrier(nowUtcMs ?? 0, allowTimeout: nowUtcMs.HasValue);
        }

        private void TryReleaseLoadBarrier(long nowUtcMs, bool allowTimeout = true)
        {
            if (!_loadBarrierActive) return;
            if (_session.State.Phase != MatchPhase.Active)
            {
                _loadBarrierActive = false;
                _loadBarrierStartUtcMs = 0;
                return;
            }

            bool hostReady = !_hostContenderId.HasValue || !DeferHostLoadedAck || _hostLoadedMatchGeneration == _matchGeneration;
            bool allRemotePeersReady = true;
            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                if (peer.LoadedMatchGeneration != _matchGeneration)
                {
                    allRemotePeersReady = false;
                    break;
                }
            }

            bool timedOut = allowTimeout &&
                            _loadBarrierStartUtcMs != long.MinValue &&
                            (nowUtcMs - _loadBarrierStartUtcMs) >= _loadBarrierTimeoutMs;
            if ((hostReady && allRemotePeersReady) || timedOut)
            {
                _loadBarrierActive = false;
                _loadBarrierStartUtcMs = 0;
                _forceCoreSnapshot = true;
                LogMessage?.Invoke($"[tick {_simTick}] Load barrier released for match gen {_matchGeneration} (timedOut={timedOut}, humans={ConnectedHumanCount})");
            }
        }

        public bool SetLobbyReady(int contenderId, bool ready)
        {
            if (_session.State.Phase != MatchPhase.Lobby || _session.State.Lobby is not { } lobby)
            {
                return false;
            }
            if (contenderId < 0 || contenderId >= lobby.Slots.Length || !lobby.Slots[contenderId].IsHuman)
            {
                return false;
            }

            lobby.Slots[contenderId].IsReady = ready;
            ReevaluateLobbyCountdown(lobby);
            BroadcastLobbySnapshot();
            return true;
        }

        public bool ConfigureLobby(int requesterContenderId, int seed, ArenaMapKind mapKind) =>
            ConfigureLobby(requesterContenderId, seed, mapKind, squadSize: null);

        public bool ConfigureLobby(int requesterContenderId, int seed, ArenaMapKind mapKind, byte? squadSize)
        {
            if (_session.State.Phase != MatchPhase.Lobby)
            {
                return false;
            }
            if (!IsLobbyAuthority(requesterContenderId))
            {
                return false;
            }

            if (squadSize.HasValue && squadSize.Value >= 1 && squadSize.Value <= 4)
            {
                _squadSize = squadSize.Value;
            }
            ResetMatch(seed, mapKind, startInLobby: true);
            return true;
        }

        public bool MovePeerToSquad(int contenderId, byte targetSquadId)
        {
            if (_session.State.Phase != MatchPhase.Lobby || _session.State.Lobby is not { } lobby)
            {
                return false;
            }
            if (contenderId < 0 || contenderId >= lobby.Slots.Length)
            {
                return false;
            }
            byte squadSize = (byte)Math.Clamp((int)lobby.SquadSize, 1, 4);
            if (squadSize <= 1)
            {
                return false;
            }

            int maxSquads = (MatchState.ContenderCount + squadSize - 1) / squadSize;
            if (targetSquadId >= maxSquads)
            {
                return false;
            }
            byte targetSq = targetSquadId;
            var srcSlot = lobby.Slots[contenderId];
            byte srcSq = srcSlot.SquadId;
            if (srcSq == targetSq)
            {
                return true;
            }

            int targetCount = 0;
            LobbySlotState? swapAi = null;
            for (int i = 0; i < lobby.Slots.Length; i++)
            {
                var s = lobby.Slots[i];
                if (s.SquadId == targetSq)
                {
                    targetCount++;
                    if (!s.IsHuman && swapAi is null)
                    {
                        swapAi = s;
                    }
                }
            }

            if (targetCount < squadSize)
            {
                srcSlot.SquadId = targetSq;
                _session.State.Contenders[contenderId].SquadId = targetSq;
            }
            else if (swapAi is not null)
            {
                swapAi.SquadId = srcSq;
                _session.State.Contenders[swapAi.SlotId].SquadId = srcSq;
                srcSlot.SquadId = targetSq;
                _session.State.Contenders[contenderId].SquadId = targetSq;
            }
            else
            {
                return false;
            }

            BroadcastLobbySnapshot();
            return true;
        }

        public bool LaunchFromLobby(int requesterContenderId)
        {
            if (_session.State.Phase != MatchPhase.Lobby || _session.State.Lobby is not { } lobby)
            {
                return false;
            }
            if (!IsLobbyAuthority(requesterContenderId))
            {
                return false;
            }

            if (lobby.ForceLaunched)
            {
                lobby.CountdownSeconds = 0f;
            }
            else
            {
                lobby.ForceLaunched = true;
                lobby.CountdownSeconds ??= LobbyState.DefaultCountdownSeconds;
                _lastBroadcastCountdownSec = (int)MathF.Ceiling(lobby.CountdownSeconds.Value);
                BroadcastLobbySnapshot();
            }
            return true;
        }

        private bool IsLobbyAuthority(int requesterContenderId) =>
            _hostContenderId.HasValue
                ? requesterContenderId == _hostContenderId.Value
                : _allowClientReset;

        private void InitLobbyMetadata(ArenaSession session)
        {
            if (session.State.Lobby is not { } lobby) return;
            lobby.HostSlotId = _hostContenderId;
            lobby.MinHumansToAutoStart = _minHumansToStart;
            lobby.SelectedMap = session.State.MapKind;
            lobby.SelectedSeed = session.State.Seed;
            lobby.SquadSize = session.State.SquadSize;
            lobby.SelectedWeatherMode = _configuredWeatherMode;
            lobby.SelectedTimeOfDayMode = _configuredTimeOfDayMode;
            lobby.CountdownSeconds = null;
            lobby.ForceLaunched = false;
            for (int i = 0; i < session.State.Contenders.Count && i < lobby.Slots.Length; i++)
            {
                var c = session.State.Contenders[i];
                lobby.Slots[i].IsHuman = c.IsHuman;
                lobby.Slots[i].Callsign = c.Name;
                lobby.Slots[i].IsReady = false;
                lobby.Slots[i].SquadId = c.SquadId;
            }
        }

        private void ReevaluateLobbyCountdown(LobbyState lobby)
        {
            if (lobby.ForceLaunched)
            {
                lobby.CountdownSeconds ??= LobbyState.DefaultCountdownSeconds;
                return;
            }

            int humanCount = 0;
            bool allReady = true;
            for (int i = 0; i < lobby.Slots.Length; i++)
            {
                if (!lobby.Slots[i].IsHuman) continue;
                humanCount++;
                if (!lobby.Slots[i].IsReady)
                {
                    allReady = false;
                }
            }

            if (humanCount >= lobby.MinHumansToAutoStart && allReady)
            {
                if (!lobby.CountdownSeconds.HasValue)
                {
                    lobby.CountdownSeconds = LobbyState.DefaultCountdownSeconds;
                    _lastBroadcastCountdownSec = -1;
                }
            }
            else
            {
                lobby.CountdownSeconds = null;
                _lastBroadcastCountdownSec = -1;
            }
        }

        public LobbySnapshotDto? BuildLobbySnapshotDto()
        {
            if (_session.State.Phase != MatchPhase.Lobby || _session.State.Lobby is not { } lobby)
            {
                return null;
            }

            var dto = new LobbySnapshotDto
            {
                HostSlotId = lobby.HostSlotId,
                MinHumansToAutoStart = lobby.MinHumansToAutoStart,
                CountdownSeconds = lobby.CountdownSeconds,
                ForceLaunched = lobby.ForceLaunched,
                SelectedMap = (byte)lobby.SelectedMap,
                SelectedSeed = lobby.SelectedSeed,
                SquadSize = lobby.SquadSize,
                SelectedWeatherMode = (byte)_configuredWeatherMode,
                SelectedTimeOfDayMode = (byte)_configuredTimeOfDayMode,
                Weather = _session.State.Weather.Clone(),
                Slots = new List<LobbySlotDto>(lobby.Slots.Length)
            };
            for (int i = 0; i < lobby.Slots.Length; i++)
            {
                var s = lobby.Slots[i];
                ulong packedCosmetics = s.IsHuman && s.SlotId >= 0 && s.SlotId < _session.State.Contenders.Count
                    ? CosmeticCatalog.PackWire(_session.State.Contenders[s.SlotId].Cosmetics)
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

        private void BroadcastLobbySnapshot()
        {
            var dto = BuildLobbySnapshotDto();
            if (dto is null || _peersByEndpoint.Count == 0) return;

            var msg = new LobbySnapshotMsg
            {
                MatchGeneration = _matchGeneration,
                Snapshot = dto
            };
            foreach (var peer in _peersByEndpoint.Values)
            {
                if (peer.Active)
                {
                    SendSchemaToPeer(peer, msg);
                }
            }
        }

        public void PollStatelessPings()
        {
            if (_disposed || _pingSocket is null) return;

            for (int i = 0; i < 64; i++)
            {
                try
                {
                    if (!_pingSocket.Poll(0, SelectMode.SelectRead))
                    {
                        break;
                    }

                    EndPoint consumeRemote = _pingSocket.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    int received = _pingSocket.ReceiveFrom(_udpPeekBuf, 0, _udpPeekBuf.Length, SocketFlags.None, ref consumeRemote);
                    if (received > 0 && SnapshotCodec.TryDecodePing(_udpPeekBuf.AsSpan(0, received), out ulong clientNonce))
                    {
                        var summary = new ServerPingSummary(
                            clientNonce,
                            ProtocolVersion: ProtocolVersion,
                            MapKind: _session.State.MapKind,
                            Phase: _session.State.Phase,
                            Humans: (byte)Math.Clamp(ConnectedHumanCount, 0, byte.MaxValue),
                            MaxHumans: (byte)Math.Clamp(_maxHumans, 1, byte.MaxValue),
                            WaveIndex: (byte)Math.Clamp(_session.State.OrbitalDrop.CurrentWaveIndex, 0, byte.MaxValue),
                            AcceptingJoin: AcceptingJoin,
                            HasPassword: false,
                            Seed: _session.State.Seed,
                            ServerName: _serverName);
                        byte[] pong = SnapshotCodec.EncodePong(in summary);
                        _pingSocket.SendTo(pong, consumeRemote);
                    }
                }
                catch (SocketException ex) when (
                    ex.SocketErrorCode == SocketError.WouldBlock ||
                    ex.SocketErrorCode == SocketError.TimedOut)
                {
                    break;
                }
                catch (SocketException ex) when (
                    ex.SocketErrorCode == SocketError.ConnectionReset ||
                    ex.SocketErrorCode == SocketError.ConnectionAborted ||
                    ex.SocketErrorCode == SocketError.Shutdown)
                {
                    break;
                }
            }
        }

        public void StepOnce(long nowUtcMs)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _stepEvents.Clear();
            PollIncoming(nowUtcMs);
            SweepTimeouts(nowUtcMs);

            if (_session.State.Phase == MatchPhase.Lobby &&
                _session.State.Lobby is { } lobby &&
                lobby.CountdownSeconds.HasValue)
            {
                lobby.CountdownSeconds = MathF.Max(0f, lobby.CountdownSeconds.Value - ArenaSession.FixedDt);
                if (lobby.CountdownSeconds.Value <= 0f)
                {
                    _lastBroadcastCountdownSec = -1;
                    if (_session.StartFromLobby(_matchGeneration))
                    {
                        BeginLoadBarrier(nowUtcMs);
                    }
                }
                else
                {
                    int wholeSec = (int)MathF.Ceiling(lobby.CountdownSeconds.Value);
                    if (wholeSec != _lastBroadcastCountdownSec)
                    {
                        _lastBroadcastCountdownSec = wholeSec;
                        BroadcastLobbySnapshot();
                    }
                }
            }

            if (_loadBarrierActive && _loadBarrierStartUtcMs == long.MinValue)
            {
                _loadBarrierStartUtcMs = nowUtcMs;
            }
            TryReleaseLoadBarrier(nowUtcMs, allowTimeout: true);

            if (!_loadBarrierActive)
            {
                _session.Step();
                _simTick++;
            }
            else
            {
                _barrierStepTick++;
            }

            if (_configuredWeatherMode == WeatherMode.LiveSion &&
                _session.State.MapKind == ArenaMapKind.Sion &&
                _liveWeatherProvider is not null &&
                _liveWeatherProvider.TryTakeUpdatedWeather(out WeatherState liveUpdated))
            {
                WeatherState resolvedLive = WeatherPresets.Resolve(
                    _configuredWeatherMode,
                    _configuredTimeOfDayMode,
                    _session.State.MapKind,
                    liveUpdated,
                    DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs));
                ApplyAuthoritativeWeather(resolvedLive, emitEvent: true);
            }

            if (_configuredTimeOfDayMode == TimeOfDayMode.Live &&
                _session.State.MapKind == ArenaMapKind.Sion)
            {
                if (_lastSolarClockRefreshUtcMs == 0)
                {
                    _lastSolarClockRefreshUtcMs = nowUtcMs;
                }
                else if (Math.Abs(nowUtcMs - _lastSolarClockRefreshUtcMs) >= 10_000)
                {
                    _lastSolarClockRefreshUtcMs = nowUtcMs;
                    WeatherState resolvedClock = WeatherPresets.Resolve(
                        _configuredWeatherMode,
                        _configuredTimeOfDayMode,
                        _session.State.MapKind,
                        _liveWeatherProvider?.LatestWeather ?? _session.State.Weather,
                        DateTimeOffset.FromUnixTimeMilliseconds(nowUtcMs));
                    ApplyAuthoritativeWeather(resolvedClock, emitEvent: true);
                }
            }

            _session.DrainStepEvents(_stepEvents);
            if (_pendingGlobalEvents.Count > 0)
            {
                _stepEvents.AddRange(_pendingGlobalEvents);
                _pendingGlobalEvents.Clear();
            }
            if (_hostContenderId.HasValue && _stepEvents.Count > 0)
            {
                _hostPendingEvents.AddRange(_stepEvents);
                if (_hostPendingEvents.Count > 4096)
                {
                    _hostPendingEvents.RemoveRange(0, _hostPendingEvents.Count - 4096);
                }
            }
            for (int i = 0; i < _stepEvents.Count; i++)
            {
                if (_stepEvents[i] is TerrainStampEvent ts)
                {
                    int stampIdx = _terrainStampHistory.Count;
                    _terrainStampHistory.Add(ts);
                    _session.State.Terrain.MapWorldToTile(ts.X, ts.Z, out int tx, out int tz);
                    _tileStampHistory[tx, tz].Add(stampIdx);
                }
                else if (_stepEvents[i] is BuildingFractureEvent be && _session.State.SionCity is { } city && be.BuildingId < city.Catalog.Buildings.Count)
                {
                    _buildingChangeHistory[be.BuildingId] = be;
                    var bmeta = city.Catalog.Buildings[be.BuildingId];
                    _tileBuildingChanges[bmeta.Tx, bmeta.Tz].Add(be.BuildingId);
                }
                else if (_stepEvents[i] is WallBreachEvent wbe && _session.State.SionCity is { } wCity && wbe.BuildingId < wCity.Catalog.Buildings.Count)
                {
                    var key = new WallCellKey(wbe.BuildingId, wbe.ZoneIndex, wbe.SegIndex, wbe.CellU, wbe.CellV, wbe.MemberKind);
                    _wallCellHistory[key] = (wbe, _simTick);
                    var bmeta = wCity.Catalog.Buildings[wbe.BuildingId];
                    _tileWallCells[bmeta.Tx, bmeta.Tz].Add(key);
                }
                else if (_stepEvents[i] is TreeStateEvent te && _session.State.SionTrees is { } trees && te.TreeId < trees.Catalog.Count)
                {
                    if (!te.IsCrackOnly)
                    {
                        _treeChangeHistory[te.TreeId] = te;
                        var placement = trees.Catalog.Trees[te.TreeId];
                        _tileTreeChanges[placement.Tx, placement.Tz].Add(te.TreeId);
                    }
                }
                else if (_stepEvents[i] is FloodlightStateEvent fe && _session.State.SionFloodlights is { } floodlights && fe.TowerId < floodlights.Catalog.Count)
                {
                    _floodlightChangeHistory[fe.TowerId] = fe;
                    var placement = floodlights.Catalog.Towers[fe.TowerId];
                    _tileFloodlightChanges[placement.Tx, placement.Tz].Add(fe.TowerId);
                }
                else if (_stepEvents[i] is CuratedPropStateEvent cpe &&
                         _session.State.SionCuratedProps is { } cprops &&
                         cprops.TryGetPropTileAndPosition(cpe.PropId, out byte cTx, out byte cTz, out _, out _, out _))
                {
                    if (!cpe.IsCrackOnly)
                    {
                        _curatedPropChangeHistory[cpe.PropId] = cpe;
                        _tileCuratedPropChanges[cTx, cTz].Add(cpe.PropId);
                    }
                }
            }

            FlushEventsAndPvsEnter();
            BroadcastSnapshots();
            if (_persistScars && (_simTick - _lastScarSaveTick) >= 1800)
            {
                FlushScarLedgerIfDirty();
            }

            if (_autoRestartSec > 0 && _session.State.Phase == MatchPhase.Completed)
            {
                _roundCompletedElapsed += ArenaSession.FixedDt;
                if (_roundCompletedElapsed >= _autoRestartSec)
                {
                    int nextSeed = _randomizeRestartSeed
                        ? MatchRules.RollFreshRandomSeed()
                        : _session.State.Seed + 1;
                    ResetMatch(nextSeed, _session.State.MapKind, startInLobby: _restartToLobby);
                }
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    QuicConnection? conn = await _endpoint.AcceptAsync(ct).ConfigureAwait(false);
                    if (conn is null)
                    {
                        break;
                    }
                    var entry = new PeerSessionEntry(conn);
                    conn.Disconnected += _ => _disconnectedQueue.Enqueue(entry);
                    _acceptedQueue.Enqueue(entry);
                    _ = Task.Run(() => ReadPeerStreamsLoopAsync(entry, ct), ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private async Task ReadPeerStreamsLoopAsync(PeerSessionEntry entry, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    QuicStream? stream = await entry.Connection.AcceptStreamAsync(ct).ConfigureAwait(false);
                    if (stream is null)
                    {
                        break;
                    }
                    _ = Task.Run(() => ReadSingleStreamAsync(entry, stream, ct), ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                _disconnectedQueue.Enqueue(entry);
            }
        }

        private async Task ReadSingleStreamAsync(PeerSessionEntry entry, QuicStream stream, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    byte[]? frame = await stream.ReadFramedAsync(ct).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }
                    Interlocked.Add(ref _bytesReceived, frame.Length);
                    _inboundSchemaQueue.Enqueue(new InboundSchemaItem(entry, stream, frame));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private void ScheduleLingerClose(PeerSessionEntry session, string reason)
        {
            if (session.CloseAtTick64.HasValue || session.Connection.IsClosed)
            {
                return;
            }
            session.CloseAtTick64 = Environment.TickCount64 + RejectOrLeaveLingerMs;
            session.CloseReason = reason;
            _lingeringCloses.Add(session);
        }

        private void SweepLingeringCloses()
        {
            if (_lingeringCloses.Count == 0) return;
            long nowTick = Environment.TickCount64;
            for (int i = _lingeringCloses.Count - 1; i >= 0; i--)
            {
                var session = _lingeringCloses[i];
                if (session.Connection.IsClosed)
                {
                    _activeSessions.Remove(session.Connection.ConnectionId);
                    _lingeringCloses.RemoveAt(i);
                    continue;
                }
                if (nowTick >= session.CloseAtTick64!.Value)
                {
                    try
                    {
                        session.Connection.Close(0, session.CloseReason ?? "Closed");
                    }
                    catch
                    {
                    }
                    _activeSessions.Remove(session.Connection.ConnectionId);
                    _lingeringCloses.RemoveAt(i);
                }
            }
        }

        private void PollIncoming(long nowUtcMs)
        {
            PollStatelessPings();

            while (_acceptedQueue.TryDequeue(out var accepted))
            {
                _activeSessions[accepted.Connection.ConnectionId] = accepted;
            }

            int processed = 0;
            while (processed < 256 && _inboundSchemaQueue.TryDequeue(out var schemaItem))
            {
                processed++;
                if (schemaItem.Session.CloseAtTick64.HasValue)
                {
                    continue;
                }
                schemaItem.Session.SchemaStream = schemaItem.Stream;
                HandleSchemaFrame(schemaItem.Session, schemaItem.Frame, nowUtcMs);
            }

            foreach (var session in _activeSessions.Values)
            {
                if (session.CloseAtTick64.HasValue || session.Connection.IsClosed)
                {
                    continue;
                }
                int dgCount = 0;
                while (dgCount < 64 && session.Connection.TryReceiveDatagram(out byte[] dg))
                {
                    dgCount++;
                    Interlocked.Increment(ref _datagramsReceived);
                    Interlocked.Add(ref _bytesReceived, dg.Length);
                    HandleLatestFrame(session, dg, nowUtcMs);
                }
            }

            while (_disconnectedQueue.TryDequeue(out var disc))
            {
                if (!disc.Connection.IsClosed)
                {
                    continue;
                }
                if (_peersByEndpoint.TryGetValue(disc.EndpointKey, out var peer) && ReferenceEquals(peer.Session, disc))
                {
                    RetirePeer(peer, SlotControlReason.HandedToAi);
                }
                if (!disc.CloseAtTick64.HasValue)
                {
                    _activeSessions.Remove(disc.Connection.ConnectionId);
                }
            }

            SweepLingeringCloses();
        }

        private void HandleSchemaFrame(PeerSessionEntry session, byte[] framePayload, long nowUtcMs)
        {
            ISchemaWireMessage msg;
            try
            {
                msg = SnapshotCodec.DeserializeSchemaMessage(framePayload);
            }
            catch
            {
                return;
            }

            string epKey = session.EndpointKey;
            switch (msg)
            {
                case JoinReqMsg join:
                    HandleJoin(session, epKey, join, nowUtcMs);
                    break;
                case LeaveMsg:
                    if (_peersByEndpoint.TryGetValue(epKey, out var leaving) && ReferenceEquals(leaving.Session, session))
                    {
                        RetirePeer(leaving, SlotControlReason.HandedToAi);
                    }
                    break;
                case EquipCargoCmdMsg equip:
                    if (_peersByEndpoint.TryGetValue(epKey, out var eqPeer) && eqPeer.Active && ReferenceEquals(eqPeer.Session, session))
                    {
                        eqPeer.LastHeardUtcMs = nowUtcMs;
                        _session.TryEquipCargo(eqPeer.AssignedContenderId, equip.CargoIndex, equip.HardpointId);
                    }
                    break;
                case JettisonModuleCmdMsg jet:
                    if (_peersByEndpoint.TryGetValue(epKey, out var jetPeer) && jetPeer.Active && ReferenceEquals(jetPeer.Session, session))
                    {
                        jetPeer.LastHeardUtcMs = nowUtcMs;
                        if (jet.ReqSeq == 0 || jet.ReqSeq <= jetPeer.LastJettisonCmdSeq)
                        {
                            break;
                        }
                        if (jetPeer.JettisonWindowStartUtcMs == 0 || nowUtcMs - jetPeer.JettisonWindowStartUtcMs >= 1000)
                        {
                            jetPeer.JettisonWindowStartUtcMs = nowUtcMs;
                            jetPeer.JettisonWindowCount = 0;
                        }
                        if (jetPeer.JettisonWindowCount >= 8)
                        {
                            break;
                        }
                        jetPeer.LastJettisonCmdSeq = jet.ReqSeq;
                        jetPeer.JettisonWindowCount++;

                        if (jet.IsMounted)
                        {
                            if (string.IsNullOrEmpty(jet.HardpointId) || jet.HardpointId.Length > 64)
                            {
                                break;
                            }
                        }
                        else if (jet.CargoIndex < 0 || jet.CargoIndex >= 64)
                        {
                            break;
                        }

                        _session.TryJettisonModule(jetPeer.AssignedContenderId, jet.IsMounted, jet.CargoIndex, jet.HardpointId);
                    }
                    break;
                case SetWeaponGroupsCmdMsg wgCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var wgPeer) && wgPeer.Active && ReferenceEquals(wgPeer.Session, session))
                    {
                        wgPeer.LastHeardUtcMs = nowUtcMs;
                        switch ((WeaponGroupCmdAction)wgCmd.ActionKind)
                        {
                            case WeaponGroupCmdAction.SetModuleMask:
                                _session.SetWeaponGroupMask(wgPeer.AssignedContenderId, wgCmd.HardpointId, wgCmd.GroupMask);
                                break;
                            case WeaponGroupCmdAction.ToggleChainFire:
                                _session.ToggleChainFireGroup(wgPeer.AssignedContenderId, wgCmd.GroupIndex);
                                break;
                            case WeaponGroupCmdAction.AutoAssign:
                                _session.AutoAssignWeaponGroups(wgPeer.AssignedContenderId);
                                break;
                        }
                    }
                    break;
                case NewMatchCmdMsg newMatch:
                    if (_peersByEndpoint.TryGetValue(epKey, out var nmPeer) && nmPeer.Active && ReferenceEquals(nmPeer.Session, session))
                    {
                        nmPeer.LastHeardUtcMs = nowUtcMs;
                        if (_allowClientReset)
                        {
                            ResetMatch(newMatch.Seed, (ArenaMapKind)newMatch.MapKind);
                        }
                    }
                    break;
                case RepairArenaCmdMsg:
                    if (_peersByEndpoint.TryGetValue(epKey, out var repPeer) && repPeer.Active && ReferenceEquals(repPeer.Session, session))
                    {
                        repPeer.LastHeardUtcMs = nowUtcMs;
                        if (_allowClientReset || (_hostContenderId.HasValue && _hostContenderId.Value == repPeer.AssignedContenderId))
                        {
                            RepairArenaScars();
                        }
                    }
                    break;
                case InteractCmdMsg interactCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var intPeer) && intPeer.Active && ReferenceEquals(intPeer.Session, session))
                    {
                        intPeer.LastHeardUtcMs = nowUtcMs;
                        if (interactCmd.ReqSeq != 0 && interactCmd.ReqSeq != intPeer.LastInteractSeq)
                        {
                            intPeer.LastInteractSeq = interactCmd.ReqSeq;
                            _session.TriggerHumanInteract(intPeer.AssignedContenderId, interactCmd.ExplicitDropId);
                        }
                    }
                    break;
                case LobbyReadyCmdMsg readyCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var readyPeer) && readyPeer.Active && ReferenceEquals(readyPeer.Session, session))
                    {
                        readyPeer.LastHeardUtcMs = nowUtcMs;
                        SetLobbyReady(readyPeer.AssignedContenderId, readyCmd.IsReady);
                    }
                    break;
                case LobbyConfigCmdMsg cfgCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var cfgPeer) && cfgPeer.Active && ReferenceEquals(cfgPeer.Session, session))
                    {
                        cfgPeer.LastHeardUtcMs = nowUtcMs;
                        byte? reqSquadSize = cfgCmd.SquadSize >= 1 && cfgCmd.SquadSize <= 4 ? cfgCmd.SquadSize : null;
                        ConfigureLobby(cfgPeer.AssignedContenderId, cfgCmd.Seed, (ArenaMapKind)cfgCmd.MapKind, reqSquadSize);
                    }
                    break;
                case LobbySquadCmdMsg sqCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var sqPeer) && sqPeer.Active && ReferenceEquals(sqPeer.Session, session))
                    {
                        sqPeer.LastHeardUtcMs = nowUtcMs;
                        MovePeerToSquad(sqPeer.AssignedContenderId, sqCmd.TargetSquadId);
                    }
                    break;
                case LobbyStartCmdMsg:
                    if (_peersByEndpoint.TryGetValue(epKey, out var startPeer) && startPeer.Active && ReferenceEquals(startPeer.Session, session))
                    {
                        startPeer.LastHeardUtcMs = nowUtcMs;
                        LaunchFromLobby(startPeer.AssignedContenderId);
                    }
                    break;
                case SetWeatherModeCmdMsg weatherCmd:
                    if (_peersByEndpoint.TryGetValue(epKey, out var weatherPeer) && weatherPeer.Active && ReferenceEquals(weatherPeer.Session, session))
                    {
                        weatherPeer.LastHeardUtcMs = nowUtcMs;
                        bool canSet = _session.State.Phase == MatchPhase.Lobby
                            ? IsLobbyAuthority(weatherPeer.AssignedContenderId)
                            : (_allowClientReset || (_hostContenderId.HasValue && _hostContenderId.Value == weatherPeer.AssignedContenderId));
                        if (canSet && Enum.IsDefined((WeatherMode)weatherCmd.WeatherMode))
                        {
                            if (weatherCmd.TimeOfDayMode is byte todByte && Enum.IsDefined((TimeOfDayMode)todByte))
                            {
                                SetEnvironment((WeatherMode)weatherCmd.WeatherMode, (TimeOfDayMode)todByte);
                            }
                            else
                            {
                                SetWeatherMode((WeatherMode)weatherCmd.WeatherMode);
                            }
                        }
                    }
                    break;
                case ClientKeepaliveMsg keepalive:
                    if (_peersByEndpoint.TryGetValue(epKey, out var keepPeer) && keepPeer.Active && ReferenceEquals(keepPeer.Session, session))
                    {
                        keepPeer.LastHeardUtcMs = nowUtcMs;
                        if (keepalive.LoadedMatchGeneration == _matchGeneration && _matchGeneration != 0)
                        {
                            keepPeer.LoadedMatchGeneration = keepalive.LoadedMatchGeneration;
                            TryReleaseLoadBarrier(nowUtcMs, allowTimeout: false);
                        }
                    }
                    break;
            }
        }

        private void RejectAndLinger(PeerSessionEntry session, string reason)
        {
            SendSchemaRaw(session, new JoinRejectedMsg { Reason = reason });
            ScheduleLingerClose(session, reason);
        }

        private void HandleJoin(PeerSessionEntry session, string epKey, JoinReqMsg join, long nowUtcMs)
        {
            if (!string.Equals(join.ClientVersion, JoinReqMsg.CurrentClientVersion, StringComparison.Ordinal))
            {
                RejectAndLinger(session,
                    $"Client version mismatch (got '{join.ClientVersion ?? string.Empty}', expected '{JoinReqMsg.CurrentClientVersion}', protocol v{ProtocolVersion}). Download the latest build at https://rtd.gamecult.org");
                return;
            }

            bool sionActiveOrSelected =
                _session.State.MapKind == ArenaMapKind.Sion ||
                _session.State.Lobby?.SelectedMap == ArenaMapKind.Sion;
            if (sionActiveOrSelected || !string.IsNullOrEmpty(join.MapAssetHash))
            {
                string expectedSionHash = ResolveServerSionAssetFingerprint();
                bool mismatch = sionActiveOrSelected
                    ? string.IsNullOrWhiteSpace(join.MapAssetHash) ||
                      string.IsNullOrWhiteSpace(expectedSionHash) ||
                      !string.Equals(join.MapAssetHash, expectedSionHash, StringComparison.Ordinal)
                    : !string.IsNullOrWhiteSpace(expectedSionHash) &&
                      !string.Equals(join.MapAssetHash, expectedSionHash, StringComparison.Ordinal);
                if (mismatch)
                {
                    RejectAndLinger(session,
                        $"Sion map asset mismatch (client='{(string.IsNullOrWhiteSpace(join.MapAssetHash) ? "<empty>" : join.MapAssetHash)}', server='{(string.IsNullOrWhiteSpace(expectedSionHash) ? "<empty>" : expectedSionHash)}'). Update your game build at https://rtd.gamecult.org");
                    return;
                }
            }

            if (_peersByEndpoint.TryGetValue(epKey, out var existing))
            {
                if (ReferenceEquals(existing.Session, session) && existing.Active)
                {
                    existing.LastHeardUtcMs = nowUtcMs;
                    SendJoinAccepted(existing);
                    return;
                }
                RetirePeer(existing, SlotControlReason.HandedToAi);
            }

            if (ConnectedHumanCount >= _maxHumans)
            {
                RejectAndLinger(session, "Server human capacity reached.");
                return;
            }

            string callsign = string.IsNullOrWhiteSpace(join.Callsign) ? $"Pilot-{_nextPeerId}" : join.Callsign.Trim();
            if (callsign.Length > 24) callsign = callsign.Substring(0, 24);

            int slotId = -1;
            SlotControlReason reason = SlotControlReason.Joined;

            if (join.ReconnectToken != Guid.Empty && _reconnectTokens.TryGetValue(join.ReconnectToken, out var saved))
            {
                if (saved.SlotId >= 0 && saved.SlotId < _session.State.Contenders.Count)
                {
                    var cand = _session.State.Contenders[saved.SlotId];
                    if (!cand.Alive)
                    {
                        RejectAndLinger(session, "Chassis destroyed.");
                        return;
                    }
                    if (cand.IsHuman || saved.SlotId == _hostContenderId)
                    {
                        RejectAndLinger(session, "Slot already occupied.");
                        return;
                    }
                    slotId = saved.SlotId;
                    reason = SlotControlReason.Reclaimed;
                }
            }

            if (slotId < 0)
            {
                for (int i = 0; i < _session.State.Contenders.Count; i++)
                {
                    if (i == _hostContenderId) continue;
                    var c = _session.State.Contenders[i];
                    if (c.Alive && !c.IsHuman)
                    {
                        slotId = i;
                        break;
                    }
                }
            }

            if (slotId < 0)
            {
                RejectAndLinger(session, "No alive contender slots available.");
                return;
            }

            CosmeticLoadout requestedCosmetics = CosmeticCatalog.UnpackWire(join.PackedRequestedCosmetics);
            CosmeticLoadout approvedCosmetics = CosmeticLoadout.Default;
            string? verifiedAccountId = null;
            IReadOnlySet<ushort> verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;

            if (_allowAllCosmetics)
            {
                approvedCosmetics = requestedCosmetics;
            }
            else if (join.ChallengeEcho is null && join.RequestCosmeticChallenge)
            {
                // Stateless anti-replay PoP challenge (0 pending-peer heap allocations).
                long nowUtcSec = nowUtcMs >= 0 ? nowUtcMs / 1000 : 0;
                JoinChallengeMsg challenge = CosmeticEntitlementVerifier.IssueChallenge(
                    _challengeHmacKey,
                    epKey,
                    _matchGeneration,
                    nowUtcSec);
                SendSchemaRaw(session, challenge);
                return;
            }
            else if (join.ChallengeEcho is not null)
            {
                long nowUtcSec = nowUtcMs >= 0 ? nowUtcMs / 1000 : 0;
                CosmeticVerificationResult ver = CosmeticEntitlementVerifier.VerifyTokenAndPop(
                    _challengeHmacKey,
                    epKey,
                    _matchGeneration,
                    nowUtcSec,
                    Volatile.Read(ref _trustedIssuerPublicKeys),
                    join.ChallengeEcho,
                    join.EntitlementTokenBytes,
                    join.ChallengePopSignature);
                if (ver.IsValid)
                {
                    verifiedAccountId = ver.AccountId;
                    verifiedSkuIds = ver.VerifiedSkuIds;
                    approvedCosmetics = CosmeticEntitlementVerifier.StripToVerified(requestedCosmetics, verifiedSkuIds);
                }
                else
                {
                    LogMessage?.Invoke($"[tick {_simTick}] Cosmetic entitlement verification failed for '{callsign}' ({epKey}): {ver.FailureReason}; stripping cosmetics to stock.");
                    approvedCosmetics = CosmeticLoadout.Default;
                }
            }
            else if (join.EntitlementTokenBytes is { Length: > 0 })
            {
                LogMessage?.Invoke($"[tick {_simTick}] Unchallenged cosmetic entitlement token from '{callsign}' ({epKey}); stripping cosmetics to stock.");
                approvedCosmetics = CosmeticLoadout.Default;
            }

            Guid token = join.ReconnectToken != Guid.Empty ? join.ReconnectToken : Guid.NewGuid();
            _reconnectTokens[token] = (slotId, callsign);
            Span<string?> prevNames = SnapshotContenderNames();
            _session.SetHumanSlot(slotId, true, callsign);
            var joinedContender = _session.State.Contenders[slotId];
            joinedContender.Cosmetics = approvedCosmetics;
            joinedContender.LoadoutVersion++;

            var peer = new ConnectedPeer
            {
                PeerId = _nextPeerId++,
                Session = session,
                RemotePeerId = session.Connection.RemotePeerId,
                EndpointKey = epKey,
                ReconnectToken = token,
                AssignedContenderId = slotId,
                Callsign = callsign,
                VerifiedAccountId = verifiedAccountId,
                VerifiedSkuIds = verifiedSkuIds,
                RequestedCosmetics = requestedCosmetics,
                ApprovedCosmetics = approvedCosmetics,
                LastHeardUtcMs = nowUtcMs
            };
            InitPeerTrackers(peer);
            _peersByEndpoint[epKey] = peer;

            SendJoinAccepted(peer);
            if (_session.State.Phase == MatchPhase.Lobby && _session.State.Lobby is { } lobby)
            {
                if (!lobby.ForceLaunched)
                {
                    lobby.CountdownSeconds = null;
                    _lastBroadcastCountdownSec = -1;
                }
                BroadcastLobbySnapshot();
            }
            LogMessage?.Invoke($"[tick {_simTick}] Peer #{peer.PeerId} '{callsign}' joined slot {slotId} ({epKey}, rpk={peer.RemotePeerId.ToHex()[..12]}), humans={ConnectedHumanCount}/{_maxHumans}");

            _stepEvents.Add(new EntitySlotControlEvent
            {
                ContenderId = slotId,
                IsHuman = true,
                Name = callsign,
                Reason = (byte)reason
            });
            EmitRenamedAiSlotControlEvents(slotId, prevNames);
        }

        private void HandleLatestFrame(PeerSessionEntry session, byte[] payload, long nowUtcMs)
        {
            if (!_peersByEndpoint.TryGetValue(session.EndpointKey, out var peer) || !peer.Active || !ReferenceEquals(peer.Session, session))
            {
                return;
            }

            peer.LastHeardUtcMs = nowUtcMs;
            ClientInputPacket pkt;
            try
            {
                if (!SnapshotCodec.TryDecodeClientInput(payload, out pkt))
                {
                    return;
                }
            }
            catch
            {
                return;
            }

            if (pkt.MatchGeneration != _matchGeneration || pkt.InputSeq <= peer.LastAcceptedInputSeq)
            {
                return;
            }

            peer.LastAcceptedInputSeq = pkt.InputSeq;
            peer.LastEchoSendMs = pkt.ClientSendMs;
            bool triggerInteract = pkt.Input.InteractPickup;
            if (pkt.InteractSeq != 0)
            {
                if (pkt.InteractSeq != peer.LastInteractSeq)
                {
                    peer.LastInteractSeq = pkt.InteractSeq;
                    triggerInteract = true;
                }
                else
                {
                    triggerInteract = false;
                }
            }
            PlayerInput appliedInput = pkt.Input with { InteractPickup = triggerInteract };
            if (appliedInput.TargetOp != TargetSelectionOp.None && appliedInput.TargetOpSeq != 0)
            {
                if (appliedInput.TargetOpSeq != peer.LastTargetOpSeq)
                {
                    peer.LastTargetOpSeq = appliedInput.TargetOpSeq;
                }
                else
                {
                    appliedInput = appliedInput with { TargetOp = TargetSelectionOp.None, ExplicitTargetStableId = 0 };
                }
            }
            if ((appliedInput.UseRepairPatch || appliedInput.UseNanokit) && appliedInput.UseRepairSeq != 0)
            {
                if (appliedInput.UseRepairSeq != peer.LastUseRepairSeq)
                {
                    peer.LastUseRepairSeq = appliedInput.UseRepairSeq;
                }
                else
                {
                    appliedInput = appliedInput with { UseRepairPatch = false, UseNanokit = false, UseRepairSeq = 0 };
                }
            }
            _session.SetHumanInput(peer.AssignedContenderId, appliedInput);
        }

        private void SweepTimeouts(long nowUtcMs)
        {
            List<ConnectedPeer>? timedOut = null;
            foreach (var peer in _peersByEndpoint.Values)
            {
                if (peer.Active && (nowUtcMs - peer.LastHeardUtcMs) > IdleTimeoutMs)
                {
                    timedOut ??= new List<ConnectedPeer>();
                    timedOut.Add(peer);
                }
            }
            if (timedOut is null) return;
            for (int i = 0; i < timedOut.Count; i++)
            {
                RetirePeer(timedOut[i], SlotControlReason.HandedToAi);
            }
        }

        private void RetirePeer(ConnectedPeer peer, SlotControlReason reason)
        {
            if (!peer.Active) return;
            string leaveReason = reason == SlotControlReason.HandedToAi ? "Connection timed out" : "Disconnected";
            if (!peer.Session.CloseAtTick64.HasValue && peer.Session.Connection.IsConnected)
            {
                SendSchemaRaw(peer.Session, new LeaveMsg
                {
                    Reason = leaveReason
                });
                ScheduleLingerClose(peer.Session, leaveReason);
            }
            peer.Active = false;
            _peersByEndpoint.Remove(peer.EndpointKey);

            int slot = peer.AssignedContenderId;
            if (slot >= 0 && slot < _session.State.Contenders.Count)
            {
                Span<string?> prevNames = SnapshotContenderNames();
                _session.SetHumanSlot(slot, false);
                var c = _session.State.Contenders[slot];
                c.Cosmetics = CosmeticLoadout.Default;
                c.LoadoutVersion++;
                _stepEvents.Add(new EntitySlotControlEvent
                {
                    ContenderId = slot,
                    IsHuman = false,
                    Name = c.Name,
                    Reason = (byte)reason
                });
                EmitRenamedAiSlotControlEvents(slot, prevNames);
            }
            if (_session.State.Phase == MatchPhase.Lobby && _session.State.Lobby is { } lobby)
            {
                ReevaluateLobbyCountdown(lobby);
                BroadcastLobbySnapshot();
            }
            TryReleaseLoadBarrier(0, allowTimeout: false);
            LogMessage?.Invoke($"[tick {_simTick}] Peer #{peer.PeerId} '{peer.Callsign}' disconnected from slot {slot} ({reason}), humans={ConnectedHumanCount}/{_maxHumans}");
        }

        private string?[] SnapshotContenderNames()
        {
            var contenders = _session.State.Contenders;
            var names = new string?[contenders.Count];
            for (int i = 0; i < contenders.Count; i++)
            {
                names[i] = contenders[i].Name;
            }
            return names;
        }

        private void EmitRenamedAiSlotControlEvents(int primarySlotId, ReadOnlySpan<string?> prevNames)
        {
            var contenders = _session.State.Contenders;
            int count = Math.Min(contenders.Count, prevNames.Length);
            for (int k = 0; k < count; k++)
            {
                if (k == primarySlotId) continue;
                var c = contenders[k];
                if (!c.IsHuman && !string.Equals(prevNames[k], c.Name, StringComparison.Ordinal))
                {
                    _stepEvents.Add(new EntitySlotControlEvent
                    {
                        ContenderId = k,
                        IsHuman = false,
                        Name = c.Name,
                        Reason = (byte)SlotControlReason.HandedToAi
                    });
                }
            }
        }

        private void InitPeerTrackers(ConnectedPeer peer)
        {
            Array.Clear(peer.DroneInNearSet);
            peer.DroneFarChunkCursor = 0;
            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                bool inPvs = c.Id == peer.AssignedContenderId || _session.IsEntityInPeerPvs(peer.AssignedContenderId, true, c.Id);
                peer.ContenderTrackers[i] = new EntityPvsTracker
                {
                    InPvs = inPvs,
                    SnapNext = false,
                    AckedLoadoutVersion = inPvs ? c.LoadoutVersion : -1,
                    AckedDamageVersion = inPvs ? c.DamageVersion : -1,
                    LastLifecycle = c.Lifecycle
                };
            }
            for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
            {
                var s = _session.State.Spectators.Spectators[i];
                bool inPvs = _session.IsEntityInPeerPvs(peer.AssignedContenderId, false, i);
                peer.SpectatorTrackers[i] = new EntityPvsTracker
                {
                    InPvs = inPvs,
                    SnapNext = false,
                    AckedLoadoutVersion = s.Id,
                    AckedDamageVersion = inPvs ? s.Grid.HitSequence : -1
                };
            }
            peer.SentDropIds.Clear();
            for (int i = 0; i < _session.State.GroundDrops.Count; i++)
            {
                var d = _session.State.GroundDrops[i];
                if (!d.PickedUp && (d.IsContested || _session.IsPointInPeerPvs(peer.AssignedContenderId, d.X, _session.State.Terrain.SampleHeight(d.X, d.Z) + 0.5f, d.Z)))
                {
                    peer.SentDropIds.Add(d.Id);
                }
            }
            peer.SentPodIds.Clear();
            peer.SentOrdnanceIds.Clear();
            peer.SentTerrainStampIndices.Clear();
            Array.Clear(peer.SentTileVersions);
            peer.SentBuildingStates.Clear();
            peer.SentWallCells.Clear();
            foreach (var kv in _buildingChangeHistory)
            {
                peer.SentBuildingStates[kv.Key] = (kv.Value.CollapsedMask, kv.Value.DamagedMask);
            }
            foreach (var kv in _wallCellHistory)
            {
                peer.SentWallCells[kv.Key] = WallCellState.UnpackMissing11Bytes(kv.Value.Event.MissingMask11);
            }
            foreach (var bs in _session.State.ScarLedger.Buildings)
            {
                peer.SentBuildingStates[bs.Key] = (bs.Value.CollapsedMask, bs.Value.DamagedMask);
                if (bs.Value.DecomposedCells is { Count: > 0 } cells)
                {
                    for (int ci = 0; ci < cells.Count; ci++)
                    {
                        var c = cells[ci];
                        var ck = new WallCellKey(c.BldgId, c.ZoneIndex, c.SegIndex, c.CellU, c.CellV, c.MemberKind);
                        peer.SentWallCells[ck] = WallCellState.UnpackMissing11Bytes(c.MissingMask11);
                    }
                }
            }
            peer.SentTreeStates.Clear();
            foreach (var kv in _treeChangeHistory)
            {
                peer.SentTreeStates[kv.Key] = kv.Value.State;
            }
            foreach (var ts in _session.State.ScarLedger.Trees)
            {
                peer.SentTreeStates[ts.Key] = ts.Value.State;
            }
            peer.SentFloodlightStates.Clear();
            foreach (var kv in _floodlightChangeHistory)
            {
                peer.SentFloodlightStates[kv.Key] = kv.Value.State;
            }
            foreach (var fs in _session.State.ScarLedger.Floodlights)
            {
                peer.SentFloodlightStates[fs.Key] = fs.Value.State;
            }
            peer.SentCuratedPropStates.Clear();
            foreach (var kv in _curatedPropChangeHistory)
            {
                peer.SentCuratedPropStates[kv.Key] = kv.Value.State;
            }
            foreach (var cp in _session.State.ScarLedger.CuratedProps)
            {
                peer.SentCuratedPropStates[cp.Key] = cp.Value.State;
            }
            for (int i = 0; i < _terrainStampHistory.Count; i++)
            {
                peer.SentTerrainStampIndices.Add(i);
            }
            var terrain = _session.State.Terrain;
            for (int tz = 0; tz < terrain.TileGridCount; tz++)
            {
                for (int tx = 0; tx < terrain.TileGridCount; tx++)
                {
                    peer.SentTileVersions[tx, tz] = terrain.VisualTileVersions[tx, tz];
                }
            }
            var activePods = _session.State.OrbitalDrop.ActivePods;
            for (int i = 0; i < activePods.Count; i++)
            {
                var pod = activePods[i];
                if (IsPodVisibleToPeer(peer.AssignedContenderId, pod))
                {
                    peer.SentPodIds.Add(pod.PodId);
                }
            }
        }

        private bool IsPodVisibleToPeer(int obsId, OrbitalPod pod)
        {
            if (pod.IsContested)
            {
                return true;
            }
            if (pod.PodKind == OrbitalPodKind.Contender)
            {
                return pod.ContenderId == obsId ||
                    _session.State.AreAllies(obsId, pod.ContenderId) ||
                    _session.IsEntityInPeerPvs(obsId, true, pod.ContenderId);
            }
            return _session.IsPointInPeerPvs(obsId, pod.X, pod.Y + 2.0f, pod.Z);
        }

        private void FlushEventsAndPvsEnter()
        {
            if (_peersByEndpoint.Count == 0) return;

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int obsId = peer.AssignedContenderId;

                // Track PVS transitions & lifecycle snaps
                uint enteredPvsMask = 0;
                for (int i = 0; i < _session.State.Contenders.Count; i++)
                {
                    var c = _session.State.Contenders[i];
                    bool inPvs = c.Id == obsId || _session.IsEntityInPeerPvs(obsId, true, c.Id);
                    ref var tracker = ref peer.ContenderTrackers[i];
                    if (c.Lifecycle != tracker.LastLifecycle)
                    {
                        bool isContinuousTouchdown =
                            tracker.LastLifecycle == ContenderLifecycle.Deploying &&
                            c.Lifecycle == ContenderLifecycle.Active;
                        if (!isContinuousTouchdown)
                        {
                            tracker.SnapNext = true;
                        }
                        tracker.LastLifecycle = c.Lifecycle;
                    }
                    if (inPvs && !tracker.InPvs)
                    {
                        tracker.SnapNext = true;
                        if (c.Lifecycle == ContenderLifecycle.Deploying && i < 32)
                        {
                            enteredPvsMask |= (1u << i);
                        }
                    }
                    tracker.InPvs = inPvs;
                }

                for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
                {
                    var s = _session.State.Spectators.Spectators[i];
                    bool inPvs = _session.IsEntityInPeerPvs(obsId, false, i);
                    ref var tracker = ref peer.SpectatorTrackers[i];
                    if (inPvs && !tracker.InPvs)
                    {
                        tracker.SnapNext = true;
                        if (tracker.AckedLoadoutVersion != s.Id || tracker.AckedDamageVersion != s.Grid.HitSequence)
                        {
                            tracker.AckedLoadoutVersion = s.Id;
                            tracker.AckedDamageVersion = s.Grid.HitSequence;
                            SendSchemaToPeer(peer, new EntitySyncSnapshotMsg
                            {
                                IsContender = false,
                                EntityId = s.Id,
                                Alive = s.Alive,
                                PosX = s.X, PosY = s.Y, PosZ = s.Z, Yaw = s.Yaw,
                                CoreHp = s.Grid.CoreHp,
                                MaxCoreHp = s.Grid.MaxCoreHp,
                                ArmorBytes = s.Grid.QuantizeArmorBytes()
                            });
                        }
                    }
                    tracker.InPvs = inPvs;
                }

                var filtered = new List<ISimEvent>(_stepEvents.Count);
                uint forceLoadoutSyncMask = 0;
                for (int i = 0; i < _session.State.GroundDrops.Count; i++)
                {
                    var d = _session.State.GroundDrops[i];
                    if (d.PickedUp || peer.SentDropIds.Contains(d.Id)) continue;
                    if (d.IsContested || _session.IsPointInPeerPvs(obsId, d.X, _session.State.Terrain.SampleHeight(d.X, d.Z) + 0.5f, d.Z))
                    {
                        peer.SentDropIds.Add(d.Id);
                        filtered.Add(new DropSpawnedEvent
                        {
                            DropId = d.Id,
                            X = d.X,
                            Z = d.Z,
                            ChassisId = d.Chassis?.Id,
                            ModuleId = d.Module?.Id,
                            RepairKind = (byte)d.RepairKind,
                            IsContested = d.IsContested,
                            IsSalvagedWreck = d.IsSalvagedWreck,
                            ArmorRatioByte = d.QuantizedArmorRatioByte
                        });
                    }
                }

                for (int e = 0; e < _stepEvents.Count; e++)
                {
                    var ev = _stepEvents[e];
                    switch (ev)
                    {
                        case ContenderLoadoutEvent loadout:
                            if (loadout.ContenderId == obsId || _session.IsEntityInPeerPvs(obsId, true, loadout.ContenderId))
                            {
                                var c = _session.State.Contenders[loadout.ContenderId];
                                peer.ContenderTrackers[loadout.ContenderId].AckedLoadoutVersion = c.LoadoutVersion;
                                peer.ContenderTrackers[loadout.ContenderId].AckedDamageVersion = c.DamageVersion;
                                filtered.Add(loadout.ContenderId == obsId
                                    ? loadout
                                    : ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: false));
                            }
                            break;
                        case ShotFiredEvent shot:
                        {
                            bool shooterVisible = shot.IsSpectatorShooter
                                ? _session.IsEntityInPeerPvs(obsId, false, shot.ShooterId)
                                : (shot.ShooterId == obsId || _session.IsEntityInPeerPvs(obsId, true, shot.ShooterId));
                            if (shooterVisible)
                            {
                                filtered.Add(shot);
                            }
                            break;
                        }
                        case HitImpactEvent hit:
                        {
                            bool shooterInPvs = (hit.IsContenderShooter && hit.ShooterId == obsId) ||
                                                (hit.ShooterId >= 0 && _session.IsEntityInPeerPvs(obsId, hit.IsContenderShooter, hit.ShooterId));
                            bool deliver = false;
                            if (hit.TargetKind == (byte)HitTargetKind.Contender && hit.TargetId >= 0 && hit.TargetId < peer.ContenderTrackers.Length)
                            {
                                bool targetInPvs = hit.TargetId == obsId || _session.IsEntityInPeerPvs(obsId, true, hit.TargetId);
                                if (targetInPvs)
                                {
                                    peer.ContenderTrackers[hit.TargetId].AckedDamageVersion = _session.State.Contenders[hit.TargetId].DamageVersion;
                                    deliver = true;
                                }
                                else if (shooterInPvs && _session.IsPointInPeerPvs(obsId, hit.HitX, hit.HitY + 0.35f, hit.HitZ))
                                {
                                    deliver = true;
                                }
                            }
                            else if (hit.TargetKind == (byte)HitTargetKind.Spectator)
                            {
                                int specIdx = _session.State.Spectators.ResolveSlotIndex(hit.TargetId);
                                bool targetInPvs = specIdx >= 0 && specIdx < peer.SpectatorTrackers.Length &&
                                                   _session.IsEntityInPeerPvs(obsId, false, specIdx);
                                if (targetInPvs)
                                {
                                    peer.SpectatorTrackers[specIdx].AckedDamageVersion = _session.State.Spectators.Spectators[specIdx].Grid.HitSequence;
                                    deliver = true;
                                }
                                else if (shooterInPvs && _session.IsPointInPeerPvs(obsId, hit.HitX, hit.HitY + 0.35f, hit.HitZ))
                                {
                                    deliver = true;
                                }
                            }
                            else
                            {
                                deliver = shooterInPvs || _session.IsPointInPeerPvs(obsId, hit.HitX, hit.HitY + 0.35f, hit.HitZ);
                            }

                            if (deliver)
                            {
                                filtered.Add(shooterInPvs ? hit : ScrubHitShooter(hit));
                            }
                            break;
                        }
                        case DropSpawnedEvent ds:
                            if (ds.IsContested || _session.IsPointInPeerPvs(obsId, ds.X, _session.State.Terrain.SampleHeight(ds.X, ds.Z) + 0.5f, ds.Z))
                            {
                                if (peer.SentDropIds.Add(ds.DropId))
                                {
                                    filtered.Add(ds);
                                }
                            }
                            break;
                        case DropPickedUpEvent dp:
                            bool pickerInPvs = dp.ContenderId == obsId ||
                                _session.IsEntityInPeerPvs(obsId, true, dp.ContenderId);
                            if (pickerInPvs || peer.SentDropIds.Contains(dp.DropId))
                            {
                                peer.SentDropIds.Remove(dp.DropId);
                                filtered.Add(pickerInPvs
                                    ? dp
                                    : new DropPickedUpEvent
                                    {
                                        DropId = dp.DropId,
                                        ContenderId = -1,
                                        RepairKind = dp.RepairKind,
                                        IsContested = dp.IsContested
                                    });
                            }
                            break;
                        case ContenderRepairEvent rep:
                            if (rep.ContenderId >= 0 && rep.ContenderId < peer.ContenderTrackers.Length &&
                                (rep.ContenderId == obsId || _session.IsEntityInPeerPvs(obsId, true, rep.ContenderId)))
                            {
                                peer.ContenderTrackers[rep.ContenderId].AckedDamageVersion = _session.State.Contenders[rep.ContenderId].DamageVersion;
                                filtered.Add(rep);
                            }
                            break;
                        case TerrainStampEvent:
                            // Delivered via 576m local geometry bubble sync below so distant live fire is never leaked
                            // while _predWorld stays 1:1 physics-synchronized before the player enters tile range.
                            break;
                        case BuildingFractureEvent:
                            // Delivered via 576m local geometry bubble sync below so distant building collapses stay synced
                            // for _predWorld without leaking remote combat telemetry.
                            break;
                        case WallBreachEvent:
                            // Delivered via 576m local geometry bubble sync below with MissingMask (and transient burst only for live ticks).
                            break;
                        case TreeStateEvent te:
                            // Non-crack transitions (Charred / Snapped) are delivered via 576m local geometry bubble sync below
                            // so distant tree scars stay synced for _predWorld without leaking remote combat telemetry.
                            // Transient IsCrackOnly shake/splinter events are forwarded live when inside peer PVS.
                            if (te.IsCrackOnly &&
                                _session.State.SionTrees is { } sTrees &&
                                te.TreeId < sTrees.Catalog.Count)
                            {
                                ref readonly var pt = ref sTrees.Catalog.AsSpan()[te.TreeId];
                                if (_session.IsPointInPeerPvs(obsId, pt.X, pt.Y + 1.5f, pt.Z))
                                {
                                    filtered.Add(te);
                                }
                            }
                            break;
                        case FloodlightStateEvent:
                            // Delivered via 576m local geometry bubble sync below so distant floodlight scars stay synced
                            // for _predWorld without leaking remote combat telemetry.
                            break;
                        case CuratedPropStateEvent cpe:
                            // Destroyed transitions are delivered via 576m local geometry bubble sync below.
                            // Transient IsCrackOnly bumps/sparks are forwarded live when inside peer PVS.
                            if (cpe.IsCrackOnly &&
                                _session.State.SionCuratedProps is { } sProps &&
                                sProps.TryGetPropTileAndPosition(cpe.PropId, out _, out _, out float pX, out float pGroundY, out float pZ))
                            {
                                if (_session.IsPointInPeerPvs(obsId, pX, pGroundY + 1.0f, pZ))
                                {
                                    filtered.Add(cpe);
                                }
                            }
                            break;
                        case DroneDestroyedEvent dde:
                            // Global skyward broadcast event (NOT PVS-filtered!) so all peers see distant drone shoot-downs
                            // and incandescent orbital replacement plunges. Stamp current _droneSnapshotSeq so remote clients
                            // reject any stale/out-of-order DroneSwarmState packets with seq <= ServerDroneSeq.
                            dde.ServerDroneSeq = _droneSnapshotSeq;
                            filtered.Add(dde);
                            break;
                        case OverheatAlertEvent oh:
                            if (oh.ContenderId == obsId)
                            {
                                filtered.Add(oh);
                            }
                            break;
                        case DropPodEvent dpe:
                        {
                            var kind = (DropPodEventKind)dpe.Kind;
                            bool inPvs = kind == DropPodEventKind.WaveAnnounced ||
                                           dpe.IsContested ||
                                           (dpe.ContenderId == obsId) ||
                                           (dpe.PodKind == (byte)OrbitalPodKind.Contender && dpe.ContenderId >= 0 &&
                                            _session.IsEntityInPeerPvs(obsId, true, dpe.ContenderId)) ||
                                           _session.IsPointInPeerPvs(obsId, dpe.X, dpe.Y + 2.0f, dpe.Z);

                            if (inPvs &&
                                dpe.PodKind == (byte)OrbitalPodKind.Contender &&
                                dpe.ContenderId >= 0 &&
                                dpe.ContenderId < 32 &&
                                (kind == DropPodEventKind.PodLaunched ||
                                 kind == DropPodEventKind.PodRetroBurnStart ||
                                 kind == DropPodEventKind.PodTouchdownBlowPetals))
                            {
                                forceLoadoutSyncMask |= (1u << dpe.ContenderId);
                            }

                            if (kind == DropPodEventKind.PodLaunched)
                            {
                                if (inPvs)
                                {
                                    peer.SentPodIds.Add(dpe.PodId);
                                    filtered.Add(dpe);
                                }
                            }
                            else if (kind == DropPodEventKind.PodTouchdownBlowPetals || kind == DropPodEventKind.PodCancelled)
                            {
                                bool wasSent = peer.SentPodIds.Remove(dpe.PodId);
                                if (inPvs && kind == DropPodEventKind.PodTouchdownBlowPetals)
                                {
                                    filtered.Add(dpe);
                                }
                                else if (wasSent)
                                {
                                    filtered.Add(new DropPodEvent
                                    {
                                        EventId = dpe.EventId,
                                        Kind = (byte)DropPodEventKind.PodCancelled,
                                        WaveIndex = dpe.WaveIndex,
                                        PodId = dpe.PodId,
                                        PodKind = dpe.PodKind,
                                        ContenderId = dpe.ContenderId == obsId ? obsId : -1,
                                        X = 0f,
                                        Y = 0f,
                                        Z = 0f,
                                        VelX = 0f,
                                        VelY = 0f,
                                        VelZ = 0f,
                                        NormalX = 0f,
                                        NormalY = 1f,
                                        NormalZ = 0f,
                                        DropId = 0,
                                        RespawnsClosed = dpe.RespawnsClosed
                                    });
                                }
                            }
                            else if (inPvs)
                            {
                                filtered.Add(dpe);
                            }
                            break;
                        }
                        case OrdnanceNodeEvent ord:
                        {
                            bool shooterInPvs = ord.IsSpectatorShooter
                                ? (ord.ShooterId >= 0 && _session.IsEntityInPeerPvs(obsId, false, ord.ShooterId))
                                : (ord.ShooterId == obsId || (ord.ShooterId >= 0 && _session.IsEntityInPeerPvs(obsId, true, ord.ShooterId)));
                            bool pointInPvs = _session.IsPointInPeerPvs(obsId, ord.PosX, ord.PosY + 0.35f, ord.PosZ);
                            byte kind = ord.Kind;
                            bool isTerminal = kind is 3 or 4 or 5; // Detonated, Intercepted, Expired
                            if (isTerminal)
                            {
                                bool wasSent = peer.SentOrdnanceIds.Remove(ord.OrdnanceId);
                                if (pointInPvs)
                                {
                                    filtered.Add(ord);
                                }
                                else if (wasSent)
                                {
                                    filtered.Add(new OrdnanceNodeEvent
                                    {
                                        OrdnanceId = ord.OrdnanceId,
                                        ParentOrdnanceId = ord.ParentOrdnanceId,
                                        Kind = (byte)OrdnanceEventKind.Expired,
                                        IsSpectatorShooter = ord.IsSpectatorShooter,
                                        ShooterId = shooterInPvs ? ord.ShooterId : -1,
                                        WeaponKey = ord.WeaponKey,
                                        NodeDefIndex = ord.NodeDefIndex,
                                        PosX = 0f,
                                        PosY = 0f,
                                        PosZ = 0f,
                                        VelX = 0f,
                                        VelY = 0f,
                                        VelZ = 0f,
                                        TargetEntityId = -1,
                                        TargetIsSpectator = false,
                                        SimTime = ord.SimTime,
                                        VisualShape = ord.VisualShape,
                                        ColorRgba = ord.ColorRgba
                                    });
                                }
                            }
                            else if (shooterInPvs || pointInPvs)
                            {
                                peer.SentOrdnanceIds.Add(ord.OrdnanceId);
                                filtered.Add(ord);
                            }
                            break;
                        }
                        case SpectatorReinforcedEvent sre:
                        {
                            bool inPvs = _session.IsEntityInPeerPvs(obsId, false, sre.SlotIndex);
                            if ((uint)sre.SlotIndex < (uint)peer.SpectatorTrackers.Length)
                            {
                                ref var tracker = ref peer.SpectatorTrackers[sre.SlotIndex];
                                tracker.InPvs = inPvs;
                                tracker.SnapNext = true;
                                tracker.AckedLoadoutVersion = sre.SpectatorId;
                                tracker.AckedDamageVersion = inPvs
                                    ? _session.State.Spectators.Spectators[sre.SlotIndex].Grid.HitSequence
                                    : -1;
                            }
                            if (inPvs)
                            {
                                filtered.Add(sre);
                            }
                            else
                            {
                                filtered.Add(new SpectatorReinforcedEvent
                                {
                                    SpectatorId = sre.SpectatorId,
                                    SlotIndex = sre.SlotIndex,
                                    Tier = sre.Tier,
                                    ChassisId = sre.ChassisId,
                                    ModuleIds = sre.ModuleIds,
                                    Mounted = sre.Mounted,
                                    Stance = sre.Stance,
                                    X = 0f,
                                    Y = 0f,
                                    Z = 0f,
                                    Yaw = 0f,
                                    VelX = 0f,
                                    VelY = 0f,
                                    VelZ = 0f,
                                    TargetContenderId = -1,
                                    InPvs = false
                                });
                            }
                            break;
                        }
                        default:
                            filtered.Add(ev);
                            break;
                    }
                }

                SyncPeerLocalGeometryBubble(peer, obsId, filtered);

                if (enteredPvsMask != 0)
                {
                    var activePods = _session.State.OrbitalDrop.ActivePods;
                    for (int i = 0; i < _session.State.Contenders.Count && i < 32; i++)
                    {
                        if ((enteredPvsMask & (1u << i)) == 0) continue;
                        var c = _session.State.Contenders[i];
                        if (c.Lifecycle != ContenderLifecycle.Deploying) continue;
                        for (int p = 0; p < activePods.Count; p++)
                        {
                            var pod = activePods[p];
                            if (pod.PodKind == OrbitalPodKind.Contender &&
                                pod.ContenderId == c.Id &&
                                peer.SentPodIds.Add(pod.PodId))
                            {
                                filtered.Add(new DropPodEvent
                                {
                                    EventId = _session.State.OrbitalDrop.AllocatePodEventId(),
                                    Kind = (byte)(pod.Phase == OrbitalPodPhase.RetroBurn
                                        ? DropPodEventKind.PodRetroBurnStart
                                        : DropPodEventKind.PodLaunched),
                                    WaveIndex = pod.WaveIndex,
                                    PodId = pod.PodId,
                                    PodKind = (byte)pod.PodKind,
                                    ContenderId = pod.ContenderId,
                                    X = pod.X,
                                    Y = pod.Y,
                                    Z = pod.Z,
                                    VelX = pod.VelX,
                                    VelY = pod.VelY,
                                    VelZ = pod.VelZ,
                                    NormalX = 0f,
                                    NormalY = 1f,
                                    NormalZ = 0f,
                                    ChassisId = pod.Chassis?.Id,
                                    ModuleId = pod.Module?.Id,
                                    DropId = pod.GroundDropId,
                                    RespawnsClosed = _session.State.OrbitalDrop.RespawnCutoffReached
                                });
                                break;
                            }
                        }
                    }
                }

                // Sync any PVS-visible contender (including local player and descending contender pods) whose loadout/damage version still differs
                for (int i = 0; i < _session.State.Contenders.Count; i++)
                {
                    ref var tracker = ref peer.ContenderTrackers[i];
                    bool forcePodSync = i < 32 && (forceLoadoutSyncMask & (1u << i)) != 0;
                    if (!tracker.InPvs && !forcePodSync) continue;
                    var c = _session.State.Contenders[i];
                    if (tracker.AckedLoadoutVersion != c.LoadoutVersion || tracker.AckedDamageVersion != c.DamageVersion)
                    {
                        tracker.AckedLoadoutVersion = c.LoadoutVersion;
                        tracker.AckedDamageVersion = c.DamageVersion;
                        SendSchemaToPeer(peer, new EntitySyncSnapshotMsg
                        {
                            IsContender = true,
                            EntityId = c.Id,
                            Alive = c.Alive,
                            PosX = c.X, PosY = c.Y, PosZ = c.Z, Yaw = c.Yaw,
                            CoreHp = c.Grid.CoreHp,
                            MaxCoreHp = c.Grid.MaxCoreHp,
                            ArmorBytes = c.Grid.QuantizeArmorBytes(),
                            ContenderLoadout = ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: c.Id == obsId)
                        });
                    }
                }

                // PVS-honest LockedTargetTelemetryEvent: emit ONLY to the locking peer, ONLY while HasLiveLos == true!
                if (obsId >= 0 && obsId < _session.State.Contenders.Count)
                {
                    var obs = _session.State.Contenders[obsId];
                    var tl = obs.TargetLock;
                    if (tl.LockedStableId != 0 && tl.HasLiveLos &&
                        TargetStableIds.TryDecode(tl.LockedStableId, out var tKind, out int tId))
                    {
                        if (tKind == TargetKind.Contender && tId >= 0 && tId < _session.State.Contenders.Count)
                        {
                            var tc = _session.State.Contenders[tId];
                            int dmgVer = tc.DamageVersion;
                            int loadVer = tc.LoadoutVersion;
                            if (tl.LastSentTargetStableId != tl.LockedStableId ||
                                tl.LastSentTargetDamageVersion != dmgVer ||
                                tl.LastSentTargetLoadoutVersion != loadVer)
                            {
                                tl.LastSentTargetStableId = tl.LockedStableId;
                                tl.LastSentTargetDamageVersion = dmgVer;
                                tl.LastSentTargetLoadoutVersion = loadVer;
                                filtered.Add(new LockedTargetTelemetryEvent
                                {
                                    TargetStableId = (ushort)tl.LockedStableId,
                                    Name = tc.Name,
                                    ChassisId = tc.Grid.Spec.Id,
                                    CoreHp = tc.Grid.CoreHp,
                                    MaxCoreHp = tc.Grid.MaxCoreHp,
                                    ArmorBytes = tc.Grid.QuantizeArmorBytes(),
                                    DamageVersion = dmgVer,
                                    VelX = tc.VelX,
                                    VelY = tc.VelY,
                                    VelZ = tc.VelZ,
                                    MaxThermalRatio = tc.MaxThermalRatio
                                });
                            }
                        }
                        else if (tKind == TargetKind.Spectator)
                        {
                            var specs = _session.State.Spectators.Spectators;
                            for (int sIdx = 0; sIdx < specs.Count; sIdx++)
                            {
                                var ts = specs[sIdx];
                                if (ts.Id != tId) continue;
                                int dmgVer = ts.Grid.HitSequence;
                                const int loadVer = 1;
                                if (tl.LastSentTargetStableId != tl.LockedStableId ||
                                    tl.LastSentTargetDamageVersion != dmgVer ||
                                    tl.LastSentTargetLoadoutVersion != loadVer)
                                {
                                    tl.LastSentTargetStableId = tl.LockedStableId;
                                    tl.LastSentTargetDamageVersion = dmgVer;
                                    tl.LastSentTargetLoadoutVersion = loadVer;
                                    filtered.Add(new LockedTargetTelemetryEvent
                                    {
                                        TargetStableId = (ushort)tl.LockedStableId,
                                        Name = $"{ts.Tier} Spectator",
                                        ChassisId = ts.Grid.Spec.Id,
                                        CoreHp = ts.Grid.CoreHp,
                                        MaxCoreHp = ts.Grid.MaxCoreHp,
                                        ArmorBytes = ts.Grid.QuantizeArmorBytes(),
                                        DamageVersion = dmgVer,
                                        VelX = ts.VelX,
                                        VelY = ts.VelY,
                                        VelZ = ts.VelZ,
                                        MaxThermalRatio = ts.Grid.ComputeMaxThermalRatio()
                                    });
                                }
                                break;
                            }
                        }
                    }
                    else if (tl.LockedStableId == 0)
                    {
                        tl.ResetTelemetryDelta();
                    }

                    if (obs.DeathRecapVersion != peer.LastSentDeathRecapVersion && obs.LastDeathRecap is { } recap)
                    {
                        peer.LastSentDeathRecapVersion = obs.DeathRecapVersion;
                        filtered.Add(DeathRecapEvent.FromReport(obs.Id, obs.DeathRecapVersion, recap));
                    }

                    if (obs.CombatStatsVersion != peer.LastSentCombatStatsVersion &&
                        (_session.State.Time - peer.LastSentCombatStatsTime >= 0.5f || !obs.Alive))
                    {
                        peer.LastSentCombatStatsVersion = obs.CombatStatsVersion;
                        peer.LastSentCombatStatsTime = _session.State.Time;
                        filtered.Add(new PlayerCombatStatsEvent
                        {
                            ContenderId = obs.Id,
                            StatsVersion = obs.CombatStatsVersion,
                            DamageDealt = obs.DamageDealt,
                            ArmorDamageDealt = obs.ArmorDamageDealt,
                            CoreDamageDealt = obs.CoreDamageDealt,
                            ComponentsDestroyed = obs.ComponentsDestroyed,
                            CoreHits = obs.CoreHits,
                            CoreBreaches = obs.CoreBreaches,
                            Kills = obs.Kills,
                            ContenderKills = obs.ContenderKills,
                            SpectatorKills = obs.SpectatorKills
                        });
                    }
                }

                if (filtered.Count > 0)
                {
                    SendSchemaToPeer(peer, new SimEventBatchMsg
                    {
                        BatchSeq = _eventBatchSeq++,
                        SimTick = _simTick,
                        SimTime = _session.State.Time,
                        MatchGeneration = _matchGeneration,
                        Events = filtered
                    });
                }
            }
        }

        private static HitImpactEvent ScrubHitShooter(HitImpactEvent hit) => new()
        {
            EventId = hit.EventId,
            HitX = hit.HitX,
            HitY = hit.HitY,
            HitZ = hit.HitZ,
            NormalX = hit.NormalX,
            NormalY = hit.NormalY,
            NormalZ = hit.NormalZ,
            SourceX = hit.HitX,
            SourceY = hit.HitY,
            SourceZ = hit.HitZ,
            TargetKind = hit.TargetKind,
            TargetId = hit.TargetId,
            CellX = hit.CellX,
            CellY = hit.CellY,
            WeaponClass = hit.WeaponClass,
            WeaponId = hit.WeaponId,
            IsAirburst = hit.IsAirburst,
            Ttl = hit.Ttl,
            NewCellArmor = hit.NewCellArmor,
            NewCellTemp = hit.NewCellTemp,
            NewCoreHp = hit.NewCoreHp,
            HitSequence = hit.HitSequence,
            ShooterId = -1,
            IsContenderShooter = false,
            ArmorDamage = hit.ArmorDamage,
            CoreDamage = hit.CoreDamage,
            Killed = hit.Killed
        };

        private void BroadcastSnapshots()
        {
            if (_peersByEndpoint.Count == 0) return;

            uint cadenceTick = _simTick + _barrierStepTick;
            bool sendCore = (cadenceTick % 2) == 0 || _forceCoreSnapshot;   // 30 Hz
            _forceCoreSnapshot = false;
            bool sendRadar = (cadenceTick % 6) == 0;  // 10 Hz
            bool hasDrones = _session.State.CameraDrones is { Count: > 0 };
            bool sendDroneNear = hasDrones && (cadenceTick % 12) == 0; // 5 Hz (36 closest + active Reentry)
            bool sendDroneFar = hasDrones && (cadenceTick % 20) == 6;  // 3 Hz (4 chunks of 51 far drones = 1.33 s full refresh)
            if (!sendCore && !sendRadar && !sendDroneNear && !sendDroneFar) return;

            if (sendCore) _snapshotSeq++;
            if (sendDroneNear || sendDroneFar) _droneSnapshotSeq++;

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                int obsId = peer.AssignedContenderId;
                var local = _session.State.Contenders[obsId];

                if (sendCore)
                {
                    SendCoreAndOrbit(peer, local);
                }

                if (sendRadar)
                {
                    SendRadar(peer, obsId);
                }

                if (sendDroneNear)
                {
                    SendDroneSwarmNear(peer, local);
                }

                if (sendDroneFar)
                {
                    SendDroneSwarmFar(peer, local);
                }
            }
        }

        private void SendDroneSwarmNear(ConnectedPeer peer, ContenderState local)
        {
            if (_session.State.CameraDrones is not { Count: > 0 } drones) return;
            int count = drones.Count;
            var ids = peer.DroneSortIds;
            var keys = peer.DroneSortKeys;

            for (int i = 0; i < count; i++)
            {
                ids[i] = (ushort)i;
                float dx = drones.PosX[i] - local.X;
                float dz = drones.PosZ[i] - local.Z;
                float distSq = dx * dx + dz * dz;
                bool isReentry = (CameraDroneLifecycle)drones.Lifecycle[i] == CameraDroneLifecycle.Reentry;
                keys[i] = isReentry ? distSq * 0.02f : distSq;
            }

            Array.Sort(keys, ids, 0, count);

            int nearCount = Math.Min(DroneNearLiveCount, count);
            Array.Clear(peer.DroneInNearSet, 0, count);
            for (int i = 0; i < nearCount; i++)
            {
                peer.DroneInNearSet[ids[i]] = true;
            }

            byte aggroByte = _session.State.Spectators.GetContenderClearanceAggroByte(local.Id);
            byte[] payload = SnapshotCodec.EncodeDroneSwarmState(
                _matchGeneration,
                _droneSnapshotSeq,
                pageFlags: 0,
                aggroByte,
                drones,
                ids.AsSpan(0, nearCount));
            SendLatestToPeer(peer, payload);
        }

        private void SendDroneSwarmFar(ConnectedPeer peer, ContenderState local)
        {
            if (_session.State.CameraDrones is not { Count: > 0 } drones) return;
            int count = drones.Count;
            var farIds = peer.DroneFarIds;
            int farCount = 0;
            for (int i = 0; i < count; i++)
            {
                if (!peer.DroneInNearSet[i])
                {
                    farIds[farCount++] = (ushort)i;
                }
            }

            if (farCount == 0) return;

            int chunkCount = ComputeDroneFarChunkCount(farCount);
            int chunkSize = ComputeDroneFarChunkSize(farCount, chunkCount);
            byte chunkIdx = (byte)(peer.DroneFarChunkCursor % chunkCount);
            peer.DroneFarChunkCursor = (byte)((chunkIdx + 1) % chunkCount);

            int start = chunkIdx * chunkSize;
            if (start >= farCount)
            {
                start = 0;
                chunkIdx = 0;
            }
            int chunkLen = Math.Min(chunkSize, farCount - start);
            if (chunkLen <= 0) return;

            byte aggroByte = _session.State.Spectators.GetContenderClearanceAggroByte(local.Id);
            byte[] payload = SnapshotCodec.EncodeDroneSwarmState(
                _matchGeneration,
                _droneSnapshotSeq,
                pageFlags: (byte)(1 + chunkIdx),
                aggroByte,
                drones,
                farIds.AsSpan(start, chunkLen));
            SendLatestToPeer(peer, payload);
        }

        public static int ComputeDroneFarChunkCount(int farCount) =>
            farCount <= 0
                ? 0
                : Math.Max(DroneFarMinChunkCount, (farCount + DroneFarMaxChunkSize - 1) / DroneFarMaxChunkSize);

        public static int ComputeDroneFarChunkSize(int farCount, int chunkCount) =>
            farCount <= 0 || chunkCount <= 0
                ? 0
                : (farCount + chunkCount - 1) / chunkCount;

        private void SendCoreAndOrbit(ConnectedPeer peer, ContenderState local)
        {
            int obsId = local.Id;
            ushort pvsMask = 0;
            var pvsContenders = new List<NetContenderState>(MatchState.ContenderCount);
            var walkerCandidates = new List<(float DistSq, NetWalkerEntry Entry)>(12);
            var combatSpecs = new List<NetSpectatorState>(12);
            var neutralSpecsHalf = new List<NetSpectatorState>(28);

            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                if (c.Id == obsId)
                {
                    pvsMask |= (ushort)(1 << c.Id);
                    continue;
                }

                if (!_session.IsEntityInPeerPvs(obsId, true, c.Id))
                {
                    continue;
                }

                pvsMask |= (ushort)(1 << c.Id);
                bool snap = peer.ContenderTrackers[c.Id].SnapNext;
                peer.ContenderTrackers[c.Id].SnapNext = false;

                float pitchDeg = MatchRules.ComputeLocalPitchDeg(
                    new Vector3(c.AimX - c.X, (float.IsNaN(c.AimY) ? c.Y : c.AimY) - c.Y, c.AimZ - c.Z),
                    new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));

                bool isRetroBurn = false;
                if (c.IsInDropPod && c.ActivePodId is { } podId)
                {
                    var pods = _session.State.OrbitalDrop.ActivePods;
                    for (int p = 0; p < pods.Count; p++)
                    {
                        if (pods[p].PodId == podId)
                        {
                            isRetroBurn = pods[p].Phase == OrbitalPodPhase.RetroBurn;
                            break;
                        }
                    }
                }

                pvsContenders.Add(new NetContenderState
                {
                    SlotId = (byte)c.Id,
                    Alive = c.Alive,
                    IsHuman = c.IsHuman,
                    Fire = c.FireCmd,
                    Brake = c.BrakeCmd,
                    Snap = snap,
                    Lifecycle = c.Lifecycle,
                    PodRetroBurn = isRetroBurn,
                    Pos = new Vector3(c.X, c.Y, c.Z),
                    Rot = new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW),
                    Vel = new Vector3(c.VelX, c.VelY, c.VelZ),
                    AimYaw = MathF.Atan2(c.AimX - c.X, c.AimZ - c.Z),
                    AimPitchDeg = pitchDeg,
                    Throttle = c.ThrottleCmd,
                    Steer = c.SteerCmd,
                    CoreHpRatio = c.Grid.MaxCoreHp > 0f ? c.Grid.CoreHp / c.Grid.MaxCoreHp : 0f,
                    MaxThermalRatio = c.MaxThermalRatio
                });

                float d2 = (c.X - local.X) * (c.X - local.X) + (c.Z - local.Z) * (c.Z - local.Z);
                if (c.IsGroundedActive && c.Grid.Spec.IsWalker && d2 <= 220f * 220f &&
                    _session.TrySampleInterpolatedWalkerPose(true, c.Id, 1f, out var ws))
                {
                    walkerCandidates.Add((d2, new NetWalkerEntry { IsContender = true, EntityId = (byte)c.Id, Snapshot = ws }));
                }
            }

            byte halfIndex = (byte)(_snapshotSeq & 1);
            var specs = _session.State.Spectators.Spectators;
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (!_session.IsEntityInPeerPvs(obsId, false, i))
                {
                    continue;
                }

                bool snap = peer.SpectatorTrackers[i].SnapNext;
                peer.SpectatorTrackers[i].SnapNext = false;

                var ns = new NetSpectatorState
                {
                    Id = (byte)i,
                    Alive = s.Alive,
                    Stance = s.Stance,
                    Snap = snap,
                    TargetContenderId = (sbyte)(s.TargetContenderId ?? -1),
                    Pos = new Vector3(s.X, s.Y, s.Z),
                    Rot = new Quaternion(s.CurrRotX, s.CurrRotY, s.CurrRotZ, s.CurrRotW),
                    Vel = new Vector3(s.VelX, s.VelY, s.VelZ)
                };

                if (s.Stance != SpectatorStance.Neutral)
                {
                    combatSpecs.Add(ns);
                    float d2 = (s.X - local.X) * (s.X - local.X) + (s.Z - local.Z) * (s.Z - local.Z);
                    if (s.Alive && s.Grid.Spec.IsWalker && d2 <= 220f * 220f &&
                        _session.TrySampleInterpolatedWalkerPose(false, s.Id, 1f, out var sws))
                    {
                        walkerCandidates.Add((d2, new NetWalkerEntry { IsContender = false, EntityId = (byte)i, Snapshot = sws }));
                    }
                }
                else if ((i & 1) == halfIndex)
                {
                    neutralSpecsHalf.Add(ns);
                }
            }

            walkerCandidates.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            var walkers = new List<NetWalkerEntry>(walkerCandidates.Count);
            for (int i = 0; i < walkerCandidates.Count; i++)
            {
                walkers.Add(walkerCandidates[i].Entry);
            }

            Vector3 localAngVel = Vector3.Zero;
            var body = _session.GetContenderBody(local.Id);
            if (body is { } bHandle)
            {
                var v = _session.World.View;
                localAngVel = new Vector3(v.AngularVelocityX[bHandle.Lane], v.AngularVelocityY[bHandle.Lane], v.AngularVelocityZ[bHandle.Lane]);
            }

            byte detectedBy = _session.State.TryGetObserverState(obsId, out var obsState) && obsState is not null
                ? (byte)Math.Clamp(obsState.DetectedByCount, 0, 255)
                : (byte)0;

            OrbitalPodPhase localPodPhase = OrbitalPodPhase.Freefall;
            if (local.IsInDropPod && local.ActivePodId is { } localPodId)
            {
                var pods = _session.State.OrbitalDrop.ActivePods;
                for (int p = 0; p < pods.Count; p++)
                {
                    if (pods[p].PodId == localPodId)
                    {
                        localPodPhase = pods[p].Phase;
                        break;
                    }
                }
            }

            var wave = _session.State.OrbitalDrop.WaveState;
            ushort nextWaveAtTick = wave.NextWaveAtSec.HasValue
                ? (ushort)Math.Clamp((int)MathF.Round(wave.NextWaveAtSec.Value / ArenaSession.FixedDt), 0, ushort.MaxValue - 1)
                : ushort.MaxValue;

            byte[] corePayload = SnapshotCodec.EncodeCorePvs(
                _matchGeneration,
                _snapshotSeq,
                _simTick,
                _session.State.Time,
                peer.LastAcceptedInputSeq,
                peer.LastEchoSendMs,
                _session.State.Spectators.SafeRadius,
                _session.State.Phase,
                _session.State.WinnerContenderId,
                detectedBy,
                pvsMask,
                local,
                localAngVel,
                pvsContenders,
                walkers,
                combatSpecs,
                out int combatSpecsWritten,
                (byte)wave.CurrentWaveIndex,
                nextWaveAtTick,
                wave.RespawnCutoffReached,
                localPodPhase,
                awaitingLoadBarrier: _loadBarrierActive);

            SendLatestToPeer(peer, corePayload);

            if (combatSpecsWritten < combatSpecs.Count || neutralSpecsHalf.Count > 0)
            {
                var packet2Specs = new List<NetSpectatorState>((combatSpecs.Count - combatSpecsWritten) + neutralSpecsHalf.Count);
                for (int i = combatSpecsWritten; i < combatSpecs.Count; i++)
                {
                    packet2Specs.Add(combatSpecs[i]);
                }
                packet2Specs.AddRange(neutralSpecsHalf);
                byte[] orbitPayload = SnapshotCodec.EncodeSpectatorOrbitHalf(
                    _matchGeneration,
                    _snapshotSeq,
                    halfIndex,
                    packet2Specs);
                SendLatestToPeer(peer, orbitPayload);
            }
        }

        private void SendRadar(ConnectedPeer peer, int obsId)
        {
            if (!_session.State.TryGetObserverState(obsId, out var obsState) || obsState is null)
            {
                return;
            }

            var cList = new List<NetRadarContact>(12);
            int contenderCount = _session.State.Contenders.Count;
            for (int cId = 0; cId < contenderCount; cId++)
            {
                if (!obsState.TryGetContenderContact(cId, out var mem) || !MatchState.IsContactOnRadar(in mem)) continue;
                cList.Add(new NetRadarContact
                {
                    EntityId = (byte)cId,
                    Visible = mem.VisibleToPlayer,
                    FaintHorizon = mem.FaintHorizonPing,
                    HasEverBeenSeen = mem.HasEverBeenSeen,
                    LastSeenAge = mem.LastSeenAge,
                    LastSeenX = mem.LastSeenX,
                    LastSeenZ = mem.LastSeenZ
                });
            }

            var sList = new List<NetRadarContact>(32);
            var specs = _session.State.Spectators.Spectators;
            for (int specIdx = 0; specIdx < specs.Count; specIdx++)
            {
                if (!obsState.TryGetSpectatorContact(specs[specIdx].Id, out var mem) || !MatchState.IsContactOnRadar(in mem)) continue;
                sList.Add(new NetRadarContact
                {
                    EntityId = (byte)specIdx,
                    Visible = mem.VisibleToPlayer,
                    FaintHorizon = mem.FaintHorizonPing,
                    HasEverBeenSeen = mem.HasEverBeenSeen,
                    LastSeenAge = mem.LastSeenAge,
                    LastSeenX = mem.LastSeenX,
                    LastSeenZ = mem.LastSeenZ
                });
            }

            byte[] payload = SnapshotCodec.EncodeRadarContacts(_matchGeneration, _snapshotSeq, cList, sList);
            SendLatestToPeer(peer, payload);
        }

        private void SendJoinAccepted(ConnectedPeer peer)
        {
            var msg = new JoinAcceptedMsg
            {
                PeerId = peer.PeerId,
                ReconnectToken = peer.ReconnectToken,
                AssignedContenderId = peer.AssignedContenderId,
                MatchGeneration = _matchGeneration,
                InitialState = BuildInitialMatchStateDto(peer.AssignedContenderId)
            };
            SendSchemaToPeer(peer, msg);

            if (_session.State.StadiumFootball.Enabled)
            {
                var sf = _session.State.StadiumFootball;
                SendSchemaToPeer(peer, new SimEventBatchMsg
                {
                    BatchSeq = _eventBatchSeq++,
                    SimTick = _simTick,
                    SimTime = _session.State.Time,
                    MatchGeneration = _matchGeneration,
                    Events = new List<ISimEvent>(1)
                    {
                        new StadiumFootballStateEvent
                        {
                            PosX = sf.PosX,
                            PosY = sf.PosY,
                            PosZ = sf.PosZ,
                            RotX = sf.RotX,
                            RotY = sf.RotY,
                            RotZ = sf.RotZ,
                            RotW = sf.RotW,
                            VelX = sf.VelX,
                            VelY = sf.VelY,
                            VelZ = sf.VelZ,
                            LastTouchedByEntityId = sf.LastTouchedByEntityId,
                            GoalScoredThisMatch = sf.GoalScoredThisMatch,
                            SnapPrev = true
                        }
                    }
                });
            }
        }

        private InitialMatchStateDto BuildInitialMatchStateDto(int forContenderId)
        {
            var squadIds = new byte[_session.State.Contenders.Count];
            for (int i = 0; i < squadIds.Length; i++)
            {
                squadIds[i] = _session.State.Contenders[i].SquadId;
            }

            var dto = new InitialMatchStateDto
            {
                MatchGeneration = _matchGeneration,
                Seed = _session.State.Seed,
                MapKind = (byte)_session.State.MapKind,
                SquadSize = _session.State.SquadSize,
                ContenderSquadIds = squadIds,
                SimTime = _session.State.Time,
                SafeRadius = _session.State.Spectators.SafeRadius,
                FinalRingCenterX = _session.State.Spectators.FinalCenterX,
                FinalRingCenterZ = _session.State.Spectators.FinalCenterZ,
                Phase = (byte)(_session.State.Phase == MatchPhase.Completed ? 1 : _session.State.Phase == MatchPhase.Lobby ? 2 : 0),
                WinnerContenderId = _session.State.WinnerContenderId,
                ConnectedHumans = ConnectedHumanCount,
                CurrentWaveIndex = _session.State.OrbitalDrop.CurrentWaveIndex,
                RespawnCutoffReached = _session.State.OrbitalDrop.RespawnCutoffReached,
                Lobby = BuildLobbySnapshotDto(),
                Weather = _session.State.Weather.Clone(),
                MapAssetHash = _session.State.MapKind == ArenaMapKind.Sion
                    ? ResolveServerSionAssetFingerprint()
                    : string.Empty
            };

            var activePods = _session.State.OrbitalDrop.ActivePods;
            for (int i = 0; i < activePods.Count; i++)
            {
                var pod = activePods[i];
                if (!IsPodVisibleToPeer(forContenderId, pod))
                {
                    continue;
                }
                dto.ActivePods.Add(new OrbitalPodDto
                {
                    PodId = pod.PodId,
                    PodKind = (byte)pod.PodKind,
                    Phase = (byte)pod.Phase,
                    WaveIndex = pod.WaveIndex,
                    ContenderId = pod.ContenderId,
                    X = pod.X,
                    Y = pod.Y,
                    Z = pod.Z,
                    VelX = pod.VelX,
                    VelY = pod.VelY,
                    VelZ = pod.VelZ,
                    Yaw = pod.Yaw,
                    ChassisId = pod.Chassis?.Id,
                    ModuleId = pod.Module?.Id,
                    RepairKind = (byte)pod.RepairKind,
                    IsContested = pod.IsContested
                });
            }

            var scarSnap = _session.State.ScarLedger.ToSnapshot();
            if (scarSnap.Terrain.Count > 0 || scarSnap.Buildings.Count > 0 || scarSnap.Trees.Count > 0 ||
                (scarSnap.Floodlights is { Count: > 0 }) ||
                (scarSnap.CuratedProps is { Count: > 0 }))
            {
                dto.PersistentScars = ArenaScarLedger.CompressSnapshot(scarSnap);
            }

            for (int i = 0; i < _session.State.Contenders.Count; i++)
            {
                var c = _session.State.Contenders[i];
                if (c.Id != forContenderId &&
                    !_session.State.AreAllies(forContenderId, c.Id) &&
                    !_session.IsEntityInPeerPvs(forContenderId, true, c.Id))
                {
                    continue;
                }
                dto.Contenders.Add(new ContenderInitialDto
                {
                    Id = c.Id,
                    Name = c.Name,
                    IsHuman = c.IsHuman,
                    X = c.X, Y = c.Y, Z = c.Z, Yaw = c.Yaw,
                    Kills = c.Kills,
                    Loadout = ArenaSession.BuildContenderLoadoutEvent(c, includeCargo: c.Id == forContenderId),
                    LifecycleByte = (byte)c.Lifecycle,
                    RespawnsRemaining = (byte)Math.Clamp(c.RespawnsRemaining, 0, 255),
                    SquadId = c.SquadId
                });
            }

            for (int i = 0; i < _session.State.Spectators.Spectators.Count; i++)
            {
                var s = _session.State.Spectators.Spectators[i];
                bool inPvs = _session.IsEntityInPeerPvs(forContenderId, false, i);
                var mounted = new List<MountedSlotDto>(s.Grid.Mounted.Count);
                for (int m = 0; m < s.Grid.Mounted.Count; m++)
                {
                    mounted.Add(new MountedSlotDto
                    {
                        ModuleId = s.Grid.Mounted[m].Spec.Id,
                        HardpointId = s.Grid.Mounted[m].HardpointId,
                        FireGroupMask = s.Grid.Mounted[m].FireGroupMask
                    });
                }
                dto.Spectators.Add(new SpectatorInitialDto
                {
                    Id = s.Id,
                    SlotIndex = i,
                    InPvs = inPvs,
                    Tier = (byte)s.Tier,
                    Stance = (byte)s.Stance,
                    X = inPvs ? s.X : 0f,
                    Y = inPvs ? s.Y : 0f,
                    Z = inPvs ? s.Z : 0f,
                    Yaw = inPvs ? s.Yaw : 0f,
                    ChassisId = s.Grid.Spec.Id,
                    CoreHp = s.Grid.CoreHp,
                    MaxCoreHp = s.Grid.MaxCoreHp,
                    ArmorBytes = s.Grid.QuantizeArmorBytes(),
                    Mounted = mounted
                });
            }

            for (int i = 0; i < _session.State.GroundDrops.Count; i++)
            {
                var d = _session.State.GroundDrops[i];
                if (d.PickedUp || (!d.IsContested && !_session.IsPointInPeerPvs(forContenderId, d.X, _session.State.Terrain.SampleHeight(d.X, d.Z) + 0.5f, d.Z)))
                {
                    continue;
                }
                dto.GroundDrops.Add(new GroundDropDto
                {
                    Id = d.Id,
                    X = d.X,
                    Z = d.Z,
                    ChassisId = d.Chassis?.Id,
                    ModuleId = d.Module?.Id,
                    PickedUp = d.PickedUp,
                    RepairKind = (byte)d.RepairKind,
                    IsContested = d.IsContested,
                    IsSalvagedWreck = d.IsSalvagedWreck,
                    ArmorRatioByte = d.QuantizedArmorRatioByte
                });
            }

            if (_session.State.CameraDrones is { Count: > 0 } cameraDrones)
            {
                dto.InitialDroneSwarmBlob = SnapshotCodec.EncodeInitialDroneSwarmBlob(cameraDrones);
            }

            return dto;
        }

        private void SendSchemaToPeer(ConnectedPeer peer, ISchemaWireMessage msg)
        {
            if (!peer.Active || peer.Session.CloseAtTick64.HasValue) return;
            SendSchemaRaw(peer.Session, msg);
        }

        private void SendSchemaRaw(PeerSessionEntry session, ISchemaWireMessage msg)
        {
            if (session.Connection.IsClosed || session.SchemaStream is null || session.SchemaStream.IsClosed)
            {
                return;
            }
            byte[] payload = SnapshotCodec.SerializeSchemaMessage(msg);
            try
            {
                session.SchemaStream.SendFramed(payload);
                Interlocked.Add(ref _bytesSent, payload.Length + 4);
            }
            catch
            {
                // Transport peer will be swept by timeout/disconnect
            }
        }

        private void SendLatestToPeer(ConnectedPeer peer, byte[] payload)
        {
            if (!peer.Active || peer.Session.CloseAtTick64.HasValue || !peer.Session.Connection.IsConnected) return;
            try
            {
                int maxDg = Math.Min(SnapshotCodec.MaxLatestDatagramBytes, peer.Session.Connection.MaxDatagramSize);
                if (payload.Length > maxDg)
                {
                    Interlocked.Increment(ref _packetsDropped);
                    Interlocked.Increment(ref _datagramsDroppedOversize);
                    return;
                }
                peer.Session.Connection.SendDatagram(payload);
                Interlocked.Increment(ref _datagramsSent);
                Interlocked.Add(ref _bytesSent, payload.Length);
            }
            catch
            {
            }
        }

        public void RepairArenaScars()
        {
            _session.RepairArenaScars();
            _inMemoryScarsByMap.Remove(_session.State.MapKind);
            _terrainStampHistory.Clear();
            ClearTileStampHistory();
            _buildingChangeHistory.Clear();
            ClearTileBuildingChanges();
            _wallCellHistory.Clear();
            ClearTileWallCells();
            _treeChangeHistory.Clear();
            ClearTileTreeChanges();
            _floodlightChangeHistory.Clear();
            ClearTileFloodlightChanges();
            _curatedPropChangeHistory.Clear();
            ClearTileCuratedPropChanges();
            FlushScarLedgerIfDirty();

            uint rev = _session.State.ScarLedger.LedgerRevision;
            var repairEv = new ArenaRepairEvent { LedgerRevision = rev };
            if (_hostContenderId.HasValue)
            {
                _hostPendingEvents.Add(repairEv);
            }

            foreach (var peer in _peersByEndpoint.Values)
            {
                if (!peer.Active) continue;
                peer.SentTerrainStampIndices.Clear();
                Array.Clear(peer.SentTileVersions);
                peer.SentBuildingStates.Clear();
                peer.SentWallCells.Clear();
                peer.SentTreeStates.Clear();
                peer.SentFloodlightStates.Clear();
                peer.SentCuratedPropStates.Clear();
                SendSchemaToPeer(peer, new SimEventBatchMsg
                {
                    BatchSeq = _eventBatchSeq++,
                    SimTick = _simTick,
                    SimTime = _session.State.Time,
                    MatchGeneration = _matchGeneration,
                    Events = new List<ISimEvent> { repairEv }
                });
            }
        }

        private void SyncPeerLocalGeometryBubble(ConnectedPeer peer, int obsId, List<ISimEvent> filtered)
        {
            if ((_terrainStampHistory.Count == 0 && _buildingChangeHistory.Count == 0 && _wallCellHistory.Count == 0 && _treeChangeHistory.Count == 0 && _floodlightChangeHistory.Count == 0 && _curatedPropChangeHistory.Count == 0) ||
                obsId < 0 || obsId >= _session.State.Contenders.Count)
            {
                return;
            }
            var obs = _session.State.Contenders[obsId];
            var terrain = _session.State.Terrain;
            terrain.MapWorldToTile(obs.X, obs.Z, out int cx, out int cz);
            int grid = terrain.TileGridCount;
            int minTx = Math.Max(0, cx - 4);
            int maxTx = Math.Min(grid - 1, cx + 4);
            int minTz = Math.Max(0, cz - 4);
            int maxTz = Math.Min(grid - 1, cz + 4);
            const float bubbleRadiusSq = 576f * 576f;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    if (_terrainStampHistory.Count > 0)
                    {
                        var list = _tileStampHistory[tx, tz];
                        if (list.Count == 0)
                        {
                            peer.SentTileVersions[tx, tz] = terrain.VisualTileVersions[tx, tz];
                        }
                        else
                        {
                            bool allSent = true;
                            for (int i = 0; i < list.Count; i++)
                            {
                                int stampIdx = list[i];
                                if (peer.SentTerrainStampIndices.Contains(stampIdx))
                                {
                                    continue;
                                }
                                var ts = _terrainStampHistory[stampIdx];
                                float dx = obs.X - ts.X;
                                float dz = obs.Z - ts.Z;
                                if (dx * dx + dz * dz <= bubbleRadiusSq)
                                {
                                    peer.SentTerrainStampIndices.Add(stampIdx);
                                    filtered.Add(ts);
                                }
                                else
                                {
                                    allSent = false;
                                }
                            }

                            if (allSent)
                            {
                                peer.SentTileVersions[tx, tz] = terrain.VisualTileVersions[tx, tz];
                            }
                        }
                    }

                    if (_buildingChangeHistory.Count > 0 && _session.State.SionCity is { } city)
                    {
                        var bldgIds = _tileBuildingChanges[tx, tz];
                        foreach (ushort bldgId in bldgIds)
                        {
                            if (!_buildingChangeHistory.TryGetValue(bldgId, out var be))
                            {
                                continue;
                            }
                            if (peer.SentBuildingStates.TryGetValue(bldgId, out var sentState) &&
                                sentState.CollapsedMask == be.CollapsedMask &&
                                sentState.DamagedMask == be.DamagedMask)
                            {
                                continue;
                            }
                            var bmeta = city.Catalog.Buildings[bldgId];
                            float bx = 0.5f * (bmeta.BoundsMin.X + bmeta.BoundsMax.X);
                            float bz = 0.5f * (bmeta.BoundsMin.Z + bmeta.BoundsMax.Z);
                            float dx = obs.X - bx;
                            float dz = obs.Z - bz;
                            if (dx * dx + dz * dz <= bubbleRadiusSq)
                            {
                                ulong newlyForPeer = be.CollapsedMask & ~sentState.CollapsedMask;
                                peer.SentBuildingStates[bldgId] = (be.CollapsedMask, be.DamagedMask);
                                filtered.Add(new BuildingFractureEvent
                                {
                                    BuildingId = bldgId,
                                    CollapsedMask = be.CollapsedMask,
                                    DamagedMask = be.DamagedMask,
                                    NewlyCollapsedMask = newlyForPeer,
                                    ImpactX = be.ImpactX,
                                    ImpactY = be.ImpactY,
                                    ImpactZ = be.ImpactZ,
                                    MaterialClass = be.MaterialClass,
                                    LeanDirX = be.LeanDirX,
                                    LeanDirZ = be.LeanDirZ,
                                    CollapseStrength = be.CollapseStrength,
                                    CollapseSeed = be.CollapseSeed,
                                    CollapseFlags = be.CollapseFlags
                                });
                            }
                        }
                    }

                    if (_wallCellHistory.Count > 0 && _session.State.SionCity is { } wCity)
                    {
                        var cellKeys = _tileWallCells[tx, tz];
                        foreach (var ck in cellKeys)
                        {
                            if (!_wallCellHistory.TryGetValue(ck, out var hist))
                            {
                                continue;
                            }
                            var (curLo, curHi) = WallCellState.UnpackMissing11Bytes(hist.Event.MissingMask11);
                            if (peer.SentWallCells.TryGetValue(ck, out var sentMasks) &&
                                sentMasks.MissingLo == curLo &&
                                sentMasks.MissingHi == curHi)
                            {
                                continue;
                            }
                            var bmeta = wCity.Catalog.Buildings[ck.BuildingId];
                            float bx = 0.5f * (bmeta.BoundsMin.X + bmeta.BoundsMax.X);
                            float bz = 0.5f * (bmeta.BoundsMin.Z + bmeta.BoundsMax.Z);
                            float dx = obs.X - bx;
                            float dz = obs.Z - bz;
                            if (dx * dx + dz * dz <= bubbleRadiusSq)
                            {
                                peer.SentWallCells[ck] = (curLo, curHi);
                                bool liveWatch = hist.UpdatedTick == _simTick;
                                filtered.Add(new WallBreachEvent
                                {
                                    BuildingId = hist.Event.BuildingId,
                                    ZoneIndex = hist.Event.ZoneIndex,
                                    SegIndex = hist.Event.SegIndex,
                                    CellU = hist.Event.CellU,
                                    CellV = hist.Event.CellV,
                                    MissingMask11 = (byte[])hist.Event.MissingMask11.Clone(),
                                    NewlyDetachedMask11 = liveWatch && hist.Event.NewlyDetachedMask11.Length > 0
                                        ? (byte[])hist.Event.NewlyDetachedMask11.Clone()
                                        : Array.Empty<byte>(),
                                    HitX = hist.Event.HitX,
                                    HitY = hist.Event.HitY,
                                    HitZ = hist.Event.HitZ,
                                    Impulse = liveWatch ? hist.Event.Impulse : 0f,
                                    MemberKind = hist.Event.MemberKind
                                });
                            }
                        }
                    }

                    if (_treeChangeHistory.Count > 0 && _session.State.SionTrees is { } trees)
                    {
                        var treeIds = _tileTreeChanges[tx, tz];
                        foreach (ushort treeId in treeIds)
                        {
                            if (!_treeChangeHistory.TryGetValue(treeId, out var te))
                            {
                                continue;
                            }
                            if (peer.SentTreeStates.TryGetValue(treeId, out byte sentState) && sentState == te.State)
                            {
                                continue;
                            }
                            var placement = trees.Catalog.Trees[treeId];
                            float dx = obs.X - placement.X;
                            float dz = obs.Z - placement.Z;
                            if (dx * dx + dz * dz <= bubbleRadiusSq)
                            {
                                peer.SentTreeStates[treeId] = te.State;
                                filtered.Add(te);
                            }
                        }
                    }

                    if (_floodlightChangeHistory.Count > 0 && _session.State.SionFloodlights is { } floodlights)
                    {
                        var towerIds = _tileFloodlightChanges[tx, tz];
                        foreach (ushort towerId in towerIds)
                        {
                            if (!_floodlightChangeHistory.TryGetValue(towerId, out var fe))
                            {
                                continue;
                            }
                            if (peer.SentFloodlightStates.TryGetValue(towerId, out byte sentState) && sentState == fe.State)
                            {
                                continue;
                            }
                            var placement = floodlights.Catalog.Towers[towerId];
                            float dx = obs.X - placement.X;
                            float dz = obs.Z - placement.Z;
                            if (dx * dx + dz * dz <= bubbleRadiusSq)
                            {
                                peer.SentFloodlightStates[towerId] = fe.State;
                                filtered.Add(fe);
                            }
                        }
                    }

                    if (_curatedPropChangeHistory.Count > 0 && _session.State.SionCuratedProps is { } curatedProps)
                    {
                        var propIds = _tileCuratedPropChanges[tx, tz];
                        foreach (ushort propId in propIds)
                        {
                            if (!_curatedPropChangeHistory.TryGetValue(propId, out var cpe))
                            {
                                continue;
                            }
                            if (peer.SentCuratedPropStates.TryGetValue(propId, out byte sentState) && sentState == cpe.State)
                            {
                                continue;
                            }
                            if (!curatedProps.TryGetPropTileAndPosition(propId, out _, out _, out float pX, out _, out float pZ))
                            {
                                continue;
                            }
                            float dx = obs.X - pX;
                            float dz = obs.Z - pZ;
                            if (dx * dx + dz * dz <= bubbleRadiusSq)
                            {
                                peer.SentCuratedPropStates[propId] = cpe.State;
                                filtered.Add(cpe);
                            }
                        }
                    }
                }
            }
        }

        private void ClearTileStampHistory()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileStampHistory[tx, tz].Clear();
                }
            }
        }

        private void ClearTileBuildingChanges()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileBuildingChanges[tx, tz].Clear();
                }
            }
        }

        private void ClearTileWallCells()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileWallCells[tx, tz].Clear();
                }
            }
        }

        private void ClearTileTreeChanges()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileTreeChanges[tx, tz].Clear();
                }
            }
        }

        private void ClearTileFloodlightChanges()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileFloodlightChanges[tx, tz].Clear();
                }
            }
        }

        private void ClearTileCuratedPropChanges()
        {
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    _tileCuratedPropChanges[tx, tz].Clear();
                }
            }
        }

        public static string ResolveScarFilePath(string? configuredPath, ArenaMapKind initialMapKind, ArenaMapKind targetMapKind)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                return ArenaScarLedgerStore.GetDefaultPath(targetMapKind);
            }

            string mapTag = targetMapKind == ArenaMapKind.Sion ? "sion" : "desert";
            if (configuredPath.EndsWith(Path.DirectorySeparatorChar) ||
                configuredPath.EndsWith(Path.AltDirectorySeparatorChar) ||
                Directory.Exists(configuredPath))
            {
                return Path.Combine(configuredPath, $"{mapTag}_scars_default.cultcache");
            }

            if (targetMapKind == initialMapKind)
            {
                return configuredPath;
            }

            string dir = Path.GetDirectoryName(configuredPath) ?? ".";
            string fileName = Path.GetFileName(configuredPath);
            string initTag = initialMapKind == ArenaMapKind.Sion ? "sion" : "desert";
            if (fileName.StartsWith(initTag + "_", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(dir, mapTag + fileName.Substring(initTag.Length));
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            return Path.Combine(dir, $"{stem}.{mapTag}{ext}");
        }

        private static string GetAssetFingerprint(int seed, ArenaMapKind mapKind) =>
            mapKind == ArenaMapKind.Sion ? SionMapLoader.Load().AssetFingerprint : $"desert:{seed}";

        private string ResolveServerSionAssetFingerprint()
        {
            if (DebugSionAssetFingerprintOverride is not null)
            {
                return DebugSionAssetFingerprintOverride() ?? string.Empty;
            }
            if (_session.State.SionMap is not null && !string.IsNullOrWhiteSpace(_session.State.SionMap.AssetFingerprint))
            {
                return _session.State.SionMap.AssetFingerprint;
            }
            try
            {
                return SionMapLoader.Load().AssetFingerprint ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private void FlushScarLedgerIfDirty(bool waitForCompletion = false)
        {
            if (!_persistScars)
            {
                if (waitForCompletion) WaitForPendingScarWrites();
                return;
            }
            string scarPath = ResolveScarFilePath(_configuredScarPath, _initialMapKind, _session.State.MapKind);
            if (string.IsNullOrWhiteSpace(scarPath))
            {
                if (waitForCompletion) WaitForPendingScarWrites();
                return;
            }
            if (!_session.State.ScarLedger.IsDirty && File.Exists(scarPath))
            {
                _lastScarSaveTick = _simTick;
                if (waitForCompletion) WaitForPendingScarWrites();
                return;
            }

            var snapshot = _session.State.ScarLedger.ToSnapshot();
            _session.State.ScarLedger.IsDirty = false;
            _lastScarSaveTick = _simTick;

            lock (_scarFlushGate)
            {
                bool replaced = false;
                for (int i = 0; i < _pendingScarWrites.Count; i++)
                {
                    if (string.Equals(_pendingScarWrites[i].Path, scarPath, StringComparison.Ordinal))
                    {
                        _pendingScarWrites[i] = (scarPath, snapshot);
                        replaced = true;
                        break;
                    }
                }
                if (!replaced)
                {
                    _pendingScarWrites.Add((scarPath, snapshot));
                }
                if (_scarFlushTask is null || _scarFlushTask.IsCompleted)
                {
                    _scarFlushTask = Task.Run(DrainScarWritesLoop);
                }
            }

            if (waitForCompletion)
            {
                WaitForPendingScarWrites();
            }
        }

        private void DrainScarWritesLoop()
        {
            while (true)
            {
                (string Path, ArenaScarLedgerSnapshot Snapshot) item;
                lock (_scarFlushGate)
                {
                    if (_pendingScarWrites.Count == 0)
                    {
                        _scarFlushTask = null;
                        return;
                    }
                    item = _pendingScarWrites[0];
                    _pendingScarWrites.RemoveAt(0);
                }

                Volatile.Write(ref _debugLastScarSaveThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    ArenaScarLedgerStore.Save(item.Path, item.Snapshot);
                }
                catch
                {
                }
            }
        }

        private void WaitForPendingScarWrites()
        {
            while (true)
            {
                Task? task;
                lock (_scarFlushGate)
                {
                    task = _scarFlushTask;
                    if (task is null && _pendingScarWrites.Count == 0)
                    {
                        return;
                    }
                }
                if (task is not null)
                {
                    try
                    {
                        task.GetAwaiter().GetResult();
                    }
                    catch
                    {
                    }
                }
                else
                {
                    Thread.Yield();
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            FlushScarLedgerIfDirty(waitForCompletion: true);
            if (_ownsLiveWeatherProvider)
            {
                _liveWeatherProvider?.Dispose();
            }
            _transportCts.Cancel();
            foreach (var session in _activeSessions.Values)
            {
                try { session.Connection.Close(0, "Server shutdown"); } catch { }
            }
            for (int i = 0; i < _lingeringCloses.Count; i++)
            {
                try { _lingeringCloses[i].Connection.Close(0, "Server shutdown"); } catch { }
            }
            _activeSessions.Clear();
            _lingeringCloses.Clear();
            _pingSocket?.Dispose();
            _endpoint.Dispose();
            try { _acceptLoopTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            _runtime.Dispose();
            _identity.Dispose();
            _transportCts.Dispose();
            _session.Dispose();
        }
    }
}
