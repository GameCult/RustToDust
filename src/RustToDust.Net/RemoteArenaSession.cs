using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using RustToDust.Core;
using RustToDust.Ymir;
using Ymir.Box3D;

namespace RustToDust.Net
{
    public sealed class RemoteArenaSession : IClientArenaSession
    {
        private const int MaxUnackedInputs = 32;
        private const float InterpDelaySec = 0.085f;
        private const float MaxTailExtrapolationSec = 0.095f;
        private const float HardSnapThresholdM = 4.0f;
        private const float ErrorDecayTauSec = 0.10f;
        private const float HalfRttEmaTauSec = 0.50f;
        public const long ClientDisconnectTimeoutMs = 15000;
        private const long CorePvsStaleFreezeMs = 350;

        private readonly record struct BufferedInput(
            uint Seq,
            PlayerInput Input,
            WalkerCheckpoint? PreWalker,
            sbyte PreDriveGearSign,
            float PreDriveReversalHoldTimer,
            float PreDriveIdleSettleTimer,
            float PreDriveDriftSnapTimer);

        private struct PoseSample
        {
            public float SimTime;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Vel;
        }

        private struct WalkerSample
        {
            public float SimTime;
            public WalkerVisualSnapshot Snap;
        }

        private struct RemoteDroneSlot
        {
            public bool Valid;
            public Vector3 AuthPos;
            public Vector3 AuthVel;
            public Vector3 VisualErrPos;
            public float AuthYaw;
            public float AuthPitch;
            public float AuthTime;
            public CameraDroneLifecycle Lifecycle;
            public CameraDroneIntensity Intensity;
            public byte HealthQuarter;
            public bool SpotlightOn;
            public bool LocallySuppressedByDestroy;
            public uint DestroySuppressedSeq;
        }

        private readonly QuicRpkIdentity _identity;
        private readonly QuicRuntime _runtime;
        private readonly QuicEndpoint _endpoint;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<byte[]> _inboundSchemaQueue = new();
        private readonly Task<(QuicConnection Connection, QuicStream SchemaStream)> _connectTask;
        private readonly KnownHostsStore? _knownHostsStore;
        private readonly string? _knownHostKey;
        private readonly QuicPeerId? _effectivePinnedPeerId;
        private readonly bool _isTofuFirstUse;
        private readonly string _callsign;
        private readonly CosmeticLoadout _requestedCosmetics;
        private readonly ulong _packedRequestedCosmetics;
        private readonly CosmeticAuthCredentials? _authCredentials;
        private readonly List<BufferedInput> _unackedInputs = new(MaxUnackedInputs);
        private readonly bool[] _contenderVisible = new bool[MatchState.ContenderCount];
        private readonly float[] _clientTrackDistAccum = new float[MatchState.ContenderCount];
        private readonly float[] _clientTrackPrevX = new float[MatchState.ContenderCount];
        private readonly float[] _clientTrackPrevZ = new float[MatchState.ContenderCount];
        private readonly bool[] _clientTrackHasPrev = new bool[MatchState.ContenderCount];
        private readonly bool[] _spectatorVisible = new bool[SpectatorRing.DefaultSpectatorCount];
        private readonly uint[] _lastCombatSpecSeenSeq = new uint[SpectatorRing.DefaultSpectatorCount];
        private readonly List<PoseSample>[] _contenderTimeline = new List<PoseSample>[MatchState.ContenderCount];
        private readonly List<PoseSample>[] _spectatorTimeline = new List<PoseSample>[SpectatorRing.DefaultSpectatorCount];
        private readonly Dictionary<int, List<WalkerSample>> _contenderWalkerTimelines = new();
        private readonly Dictionary<int, List<WalkerSample>> _spectatorWalkerTimelines = new();
        private readonly Dictionary<int, Vector3> _podErrPos = new();
        private readonly Dictionary<int, Quaternion> _podErrRot = new();
        private readonly List<int> _podErrKeysScratch = new();
        private readonly Dictionary<int, float> _pingSamples = new();
        private readonly List<ISimEvent> _pendingClientEvents = new();
        private readonly RemoteDroneSlot[] _remoteDrones = new RemoteDroneSlot[CameraDroneSwarm.MaxCapacity];
        private readonly List<NetCameraDroneRecord> _initialDroneScratch = new(CameraDroneSwarm.DefaultDroneCount);
        private int _remoteDroneCount;
        private uint _lastDroneSwarmSeq;
        private float _droneClockSec;

        private MatchState _viewState;
        private Box3DSoaWorld? _predWorld;
        private readonly Box3DPhysicsTileSync _predTileSync = new();
        private Box3DSoaBodyHandle? _predBody;
        private WalkerState? _predWalker;
        private string _predChassisId = string.Empty;

        public Box3DPhysicsTileSync PredTileSync => _predTileSync;

        private Vector3 _predErrorPos;
        private Quaternion _predErrorRot = Quaternion.Identity;
        private bool _pendingChassisSwapSnap;

        private Guid _reconnectToken;
        private uint _matchGeneration;
        private uint _nextInputSeq = 1;
        private uint _nextCmdSeq = 1;
        private ushort _interactSeq;
        private bool _prevInteractPressed;
        private byte _targetOpSeq;
        private TargetSelectionOp _latchedTargetOp;
        private ushort _latchedExplicitTargetId;
        private int _targetOpRepeatTicks;
        private byte _useRepairSeq;
        private bool _latchedUseRepairPatch;
        private bool _latchedUseNanokit;
        private int _useRepairRepeatTicks;
        private QuicConnection? _conn;
        private QuicStream? _schemaStream;
        private bool _connectHandled;
        private bool _gracefulLeaveSent;
        private bool _isRpkPinMismatch;
        private string? _rpkMismatchHostKey;
        private uint _lastSnapshotSeq;
        private uint _lastCorePvsSimTick;
        private float _lastCorePvsDriftSnapTimer;
        private PlayerInput _lastAckedInput;
        private LockedTargetTelemetryEvent? _sameFrameTelemetry;
        private uint _sameFrameTelemetryTick;
        private uint _lastOrbitSeq;
        private uint _lastRadarSeq;
        private int _localContenderId;
        private int _localDetectedByCount;
        private float _latestServerSimTime;
        private float _renderTime;
        private int _pingMs;
        private float _smoothedHalfRttSec;
        private float _lastRttUpdateSimTime;
        private bool _hasSmoothedHalfRtt;
        private int _connectedHumans = 1;
        private long _lastServerPacketUtcMs;
        private long _lastCorePvsUtcMs;
        private long _lastKeepaliveUtcMs;
        private long _manualClockUtcMs = -1;
        private bool _hasPendingDirtyPredTiles;
        private LobbySnapshotDto? _lobbyState;
        private float _podStepAccum;
        private float _timeSinceLastPhysicsPodStep;
        private bool _physicsPodSteppingActive;
        private bool _joinSent;
        private bool _joined;
        private bool _everJoined;
        private bool _awaitingLoadBarrier;
        private uint _loadedMatchGeneration;
        private string? _lastError;
        private bool _disposed;

        public RemoteArenaSession(
            IPEndPoint serverEndPoint,
            QuicPeerId? expectedServerPeerId = null,
            string callsign = "Pilot",
            Guid reconnectToken = default,
            CosmeticLoadout? requestedCosmetics = null,
            CosmeticAuthCredentials? authCredentials = null,
            KnownHostsStore? knownHostsStore = null,
            string? knownHostKey = null)
        {
            _callsign = string.IsNullOrWhiteSpace(callsign) ? "Pilot" : callsign.Trim();
            _reconnectToken = reconnectToken;
            _requestedCosmetics = CosmeticCatalog.Sanitize(requestedCosmetics);
            _packedRequestedCosmetics = CosmeticCatalog.PackWire(_requestedCosmetics);
            _authCredentials = authCredentials;

            for (int i = 0; i < _contenderTimeline.Length; i++) _contenderTimeline[i] = new List<PoseSample>(16);
            for (int i = 0; i < _spectatorTimeline.Length; i++) _spectatorTimeline[i] = new List<PoseSample>(16);

            _viewState = new MatchState(42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false, buildNavigation: false);
            for (int i = 0; i < _contenderVisible.Length; i++) _contenderVisible[i] = i == 0;

            QuicTrustPolicy trustPolicy;
            if (expectedServerPeerId.HasValue)
            {
                if (expectedServerPeerId.Value.IsValid)
                {
                    _effectivePinnedPeerId = expectedServerPeerId.Value;
                    trustPolicy = QuicTrustPolicy.Pinned(expectedServerPeerId.Value);
                }
                else
                {
                    trustPolicy = QuicTrustPolicy.Default;
                }
            }
            else if (knownHostsStore is not null && !string.IsNullOrWhiteSpace(knownHostKey))
            {
                _knownHostsStore = knownHostsStore;
                _knownHostKey = knownHostKey.Trim();
                if (knownHostsStore.TryGetPinnedPeer(_knownHostKey, out var savedPin) && savedPin.IsValid)
                {
                    _effectivePinnedPeerId = savedPin;
                    trustPolicy = QuicTrustPolicy.Pinned(savedPin);
                }
                else
                {
                    _isTofuFirstUse = true;
                    trustPolicy = QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
                }
            }
            else
            {
                trustPolicy = QuicTrustPolicy.Default;
            }

            _identity = authCredentials is { DevicePrivateKeySeed.Length: QuicRpkIdentity.SeedSize }
                ? QuicRpkIdentity.FromSeed(authCredentials.DevicePrivateKeySeed)
                : QuicRpkIdentity.Generate();
            _runtime = new QuicRuntime();
            try
            {
                var bindEp = new IPEndPoint(
                    serverEndPoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
                    0);
                _endpoint = QuicEndpoint.BindClient(_runtime, bindEp, _identity, trustPolicy);
            }
            catch
            {
                _runtime.Dispose();
                _identity.Dispose();
                _cts.Dispose();
                throw;
            }

            _connectTask = ConnectAndOpenStreamAsync(serverEndPoint, _effectivePinnedPeerId, _cts.Token);
            _lastServerPacketUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _lastCorePvsUtcMs = _lastServerPacketUtcMs;
        }

        private async Task<(QuicConnection Connection, QuicStream SchemaStream)> ConnectAndOpenStreamAsync(
            IPEndPoint serverEndPoint,
            QuicPeerId? expectedPeerId,
            CancellationToken ct)
        {
            QuicConnection conn = await _endpoint.ConnectAsync(serverEndPoint, expectedPeerId, cancellationToken: ct).ConfigureAwait(false);
            try
            {
                QuicStream stream = await conn.OpenBidirectionalStreamAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => ReadSchemaLoopAsync(stream, ct), ct);
                return (conn, stream);
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        private async Task ReadSchemaLoopAsync(QuicStream stream, CancellationToken ct)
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
                    _inboundSchemaQueue.Enqueue(frame);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        public bool EnableBackgroundCollisionWarm { get; set; } = true;
        public bool IsCorePvsStale => _joined && (CurrentClockUtcMs() - _lastCorePvsUtcMs) > CorePvsStaleFreezeMs;
        public Func<byte[], bool>? DebugInboundLatestDropFilter { get; set; }
        public void DebugInjectInboundLatestPayload(ReadOnlySpan<byte> payload) => HandleLatestFrame(payload, CurrentClockUtcMs());
        internal string? DebugSionAssetFingerprintOverride { get; set; }
        internal Box3DPhysicsTileSync PredictionTileSync => _predTileSync;
        internal int LastPredictionTileFlushCount { get; private set; }
        internal Action<JoinChallengeMsg, byte[], byte[]>? DebugOnJoinChallengeAnswered { get; set; }
        internal Func<JoinChallengeMsg, (JoinChallengeMsg Echo, byte[] TokenBytes, byte[] PopSignature)>? DebugOverrideChallengeResponse { get; set; }
        public Guid ReconnectToken => _reconnectToken;
        public bool IsJoined => _joined;
        public bool IsRpkPinMismatch => _isRpkPinMismatch;
        public string? RpkMismatchHostKey => _rpkMismatchHostKey;
        public bool HasEverJoined => _everJoined;
        private bool IsConnectionLive => _conn is { IsConnected: true };
        public uint LastSnapshotSeq => _lastSnapshotSeq;
        internal uint LastSubmittedInputSeq => _nextInputSeq - 1;
        public int UnackedInputCount => _unackedInputs.Count;
        public Vector3 CurrentPredictionError => _predErrorPos;
        public float? PredictedWalkerSimTime => _predWalker is { Initialized: true } ? _predWalker.SimTime : null;

        public MatchState ViewState => _viewState;
        public int LocalContenderId => _localContenderId;
        public ContenderState LocalContender => _viewState.Contenders[_localContenderId];
        public TargetLockState LocalTargetLock => LocalContender.TargetLock;

        public ClientMatchOutcome LocalOutcome =>
            _viewState.Phase == MatchPhase.Lobby
                ? ClientMatchOutcome.Active
                : _viewState.Phase == MatchPhase.Active
                    ? ((LocalContender.Alive || LocalContender.WaitingForRespawn) ? ClientMatchOutcome.Active : ClientMatchOutcome.Defeat)
                    : ((_viewState.WinnerContenderId == _localContenderId ||
                        (_viewState.WinnerContenderId.HasValue && _viewState.AreAllies(_localContenderId, _viewState.WinnerContenderId.Value)))
                        ? ClientMatchOutcome.Victory
                        : ClientMatchOutcome.Defeat);

        public int LocalDetectedByCount => _localDetectedByCount;
        public DeathRecapReport? LocalDeathRecap => LocalContender.LastDeathRecap;
        public PlayerMatchStats LocalMatchStats => LocalContender.GetMatchStats(_viewState);

        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem)
        {
            if (_viewState.TryGetObserverState(_localContenderId, out var obs) && obs is not null)
            {
                return obs.TryGetContenderContact(contenderId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem)
        {
            if (_viewState.TryGetObserverState(_localContenderId, out var obs) && obs is not null)
            {
                return obs.TryGetSpectatorContact(spectatorId, out mem);
            }
            mem = PlayerContactMemory.Empty;
            return false;
        }

        public NetworkStatusSnapshot ConnectionStatus =>
            new(
                NetworkMode.RemoteClient,
                Connected: _joined && IsConnectionLive,
                PingMs: _pingMs,
                ConnectedHumans: _connectedHumans,
                MaxHumans: MatchState.ContenderCount,
                StateLabel: (_joined && IsConnectionLive)
                    ? $"ONLINE ({_pingMs} ms)"
                    : (_lastError is not null ? $"DISCONNECTED ({_lastError})" : (_everJoined ? "DISCONNECTED" : "CONNECTING")),
                LastError: _lastError);

        public IReadOnlyList<OrbitalPod> ActivePods => _viewState.OrbitalDrop.ActivePods;
        public DropWaveState DropWaveState => _viewState.OrbitalDrop.WaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => _viewState.PodEvents;
        public LobbySnapshotDto? LobbyState => _viewState.Phase == MatchPhase.Lobby ? _lobbyState : null;
        public bool DeferMapLoadedAck { get; set; }
        public bool IsAwaitingLoadBarrier => _awaitingLoadBarrier;

        public void NotifyClientMapLoaded()
        {
            if (_disposed || _matchGeneration == 0) return;
            _loadedMatchGeneration = _matchGeneration;
            if (_joined && IsConnectionLive)
            {
                long nowMs = CurrentClockUtcMs();
                _lastKeepaliveUtcMs = nowMs;
                SendSchemaMessage(new ClientKeepaliveMsg
                {
                    ClientSendMs = unchecked((uint)nowMs),
                    LoadedMatchGeneration = _loadedMatchGeneration
                });
            }
        }

        public bool IsContenderVisible(int contenderId) =>
            contenderId >= 0 && contenderId < _contenderVisible.Length && _contenderVisible[contenderId];

        public bool IsSpectatorVisible(int spectatorId)
        {
            int idx = _viewState.Spectators.ResolveSlotIndex(spectatorId);
            return idx >= 0 && idx < _spectatorVisible.Length && _spectatorVisible[idx];
        }

        public bool WaitUntilJoined(TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                PumpNetwork();
                if (_joined) return true;
                if (_lastError is not null) return false;
                Thread.Sleep(2);
            }
            return _joined;
        }

        public void DisconnectGracefully(string reason = "Leave")
        {
            if (_disposed) return;
            try
            {
                if (!_gracefulLeaveSent && _conn is { IsConnected: true } && _schemaStream is { IsClosed: false })
                {
                    _gracefulLeaveSent = true;
                    SendSchemaMessage(new LeaveMsg { Reason = reason });
                    Thread.Sleep(20);
                    _conn.Close(0, reason);
                }
                else if (_conn is { IsClosed: false })
                {
                    _conn.Close(0, reason);
                }
            }
            catch
            {
            }
        }

        public void BeginRenderFrame(double dt, float physicsAlpha)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            PumpNetwork();

            float fdt = (float)Math.Max(0.0, dt);
            MatchRules.AdvanceTracers(_viewState, fdt);
            MatchRules.AdvanceHitEvents(_viewState, fdt);

            bool corePvsStale = IsCorePvsStale;
            if (corePvsStale || _awaitingLoadBarrier)
            {
                _podStepAccum = 0f;
                if (corePvsStale)
                {
                    LocalContender.SnapPreviousPose();
                    if (_predWalker is { Initialized: true })
                    {
                        _predWalker.SnapshotPrev();
                    }
                    FindActivePodForContender(_localContenderId)?.SnapPreviousPose();
                }
                else
                {
                    var pods = _viewState.OrbitalDrop.ActivePods;
                    for (int i = 0; i < pods.Count; i++)
                    {
                        pods[i].SnapPreviousPose();
                    }
                }
            }
            else if (_joined && fdt > 0f)
            {
                _timeSinceLastPhysicsPodStep += fdt;
                if (_timeSinceLastPhysicsPodStep > 0.25f)
                {
                    _physicsPodSteppingActive = false;
                }
                if (!_physicsPodSteppingActive)
                {
                    _podStepAccum += fdt;
                    while (_podStepAccum >= ArenaSession.FixedDt)
                    {
                        StepAllReplicatedPods(ArenaSession.FixedDt);
                        _podStepAccum -= ArenaSession.FixedDt;
                    }
                }
            }

            if (_joined)
            {
                float targetRender = Math.Max(0f, _latestServerSimTime - InterpDelaySec);
                float driftErr = targetRender - _renderTime;
                float rateScale = Math.Clamp(1f + driftErr * 0.65f, 0.92f, 1.08f);
                _renderTime += fdt * rateScale;

                float minHardReset = _latestServerSimTime - 0.50f;
                float maxHardReset = _latestServerSimTime + 0.50f;
                float maxRender = _latestServerSimTime + MaxTailExtrapolationSec;
                if (_renderTime < minHardReset || _renderTime > maxHardReset)
                {
                    _renderTime = targetRender;
                }
                else if (_renderTime > maxRender)
                {
                    _renderTime = maxRender;
                }
            }

            if (fdt > 0f)
            {
                float decay = MathF.Exp(-fdt / ErrorDecayTauSec);
                _predErrorPos *= decay;
                if (_predErrorPos.LengthSquared() < 1e-8f)
                {
                    _predErrorPos = Vector3.Zero;
                }
                _predErrorRot = Quaternion.Slerp(_predErrorRot, Quaternion.Identity, 1f - decay);
                if (MathF.Abs(_predErrorRot.W) > 0.999999f)
                {
                    _predErrorRot = Quaternion.Identity;
                }

                if (_podErrPos.Count > 0 || _podErrRot.Count > 0)
                {
                    DecayNonContenderPodErrors(decay);
                }

                if (_joined && _remoteDroneCount > 0)
                {
                    _droneClockSec += fdt;
                    float droneErr = _latestServerSimTime - _droneClockSec;
                    if (MathF.Abs(droneErr) > 0.35f)
                    {
                        _droneClockSec = _latestServerSimTime;
                    }
                    else
                    {
                        _droneClockSec += droneErr * Math.Clamp(fdt * 3.0f, 0f, 0.25f);
                    }

                    for (int i = 0; i < _remoteDroneCount; i++)
                    {
                        if (_remoteDrones[i].Valid && _remoteDrones[i].VisualErrPos.LengthSquared() > 1e-8f)
                        {
                            _remoteDrones[i].VisualErrPos *= decay;
                            if (_remoteDrones[i].VisualErrPos.LengthSquared() < 1e-8f)
                            {
                                _remoteDrones[i].VisualErrPos = Vector3.Zero;
                            }
                        }
                    }
                }

                if (_joined)
                {
                    CoolRemoteThermalGrids(Math.Clamp(fdt, 0f, 0.05f));
                }
            }

            if (_joined && !_awaitingLoadBarrier && _viewState.MapKind == ArenaMapKind.Desert && _viewState.Phase == MatchPhase.Active)
            {
                StampClientDesertTracks(physicsAlpha);
            }
        }

        private void StampClientDesertTracks(float physicsAlpha)
        {
            int count = Math.Min(_viewState.Contenders.Count, MatchState.ContenderCount);
            for (int i = 0; i < count; i++)
            {
                var c = _viewState.Contenders[i];
                if (!c.IsGroundedActive || (i != _localContenderId && !IsContenderVisible(i)))
                {
                    _clientTrackHasPrev[i] = false;
                    _clientTrackDistAccum[i] = 0f;
                    continue;
                }

                var (pos, rot, vel) = GetInterpolatedContenderPose(i, physicsAlpha);
                if (!_clientTrackHasPrev[i])
                {
                    _clientTrackPrevX[i] = pos.X;
                    _clientTrackPrevZ[i] = pos.Z;
                    _clientTrackHasPrev[i] = true;
                    continue;
                }

                float dx = pos.X - _clientTrackPrevX[i];
                float dz = pos.Z - _clientTrackPrevZ[i];
                _clientTrackPrevX[i] = pos.X;
                _clientTrackPrevZ[i] = pos.Z;

                float stepDist = MathF.Sqrt(dx * dx + dz * dz);
                if (stepDist > 20.0f)
                {
                    _clientTrackDistAccum[i] = 0f;
                    continue;
                }

                float horizSpeed = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
                float groundY = _viewState.Terrain.SampleHeight(pos.X, pos.Z);
                if (horizSpeed > 2.0f && !c.TouchdownOnRoof && pos.Y - MatchRules.GetRideHeight(c.Grid.Spec) <= groundY + 0.65f)
                {
                    _clientTrackDistAccum[i] += stepDist;
                    if (_clientTrackDistAccum[i] >= 2.2f)
                    {
                        _clientTrackDistAccum[i] = 0f;
                        var fwd = Vector3.Transform(Vector3.UnitZ, NormalizeQuat(rot));
                        float yaw = MathF.Atan2(fwd.X, fwd.Z);
                        _viewState.Terrain.StampTrack(pos.X, pos.Z, yaw, MathF.Max(2.6f, c.Grid.Spec.HalfWidth * 2.1f), 3.4f);
                    }
                }
            }
        }

        private void CoolRemoteThermalGrids(float coolDt)
        {
            if (coolDt <= 0f)
            {
                return;
            }
            const float warmThreshold = ChassisGrid.AmbientTemp + 0.05f;
            var contenders = _viewState.Contenders;
            for (int i = 0; i < contenders.Count; i++)
            {
                if (i == _localContenderId)
                {
                    continue;
                }
                var c = contenders[i];
                if (!c.Alive)
                {
                    continue;
                }
                if (HasWarmThermalCell(c.Grid, warmThreshold))
                {
                    c.Grid.StepHeat(coolDt);
                    c.MaxThermalRatio = c.Grid.ComputeMaxThermalRatio();
                }
            }

            var spectators = _viewState.Spectators.Spectators;
            for (int i = 0; i < spectators.Count; i++)
            {
                var spec = spectators[i];
                if (!spec.Alive)
                {
                    continue;
                }
                if (HasWarmThermalCell(spec.Grid, warmThreshold))
                {
                    spec.Grid.StepHeat(coolDt);
                }
            }
        }

        private static bool HasWarmThermalCell(ChassisGrid grid, float threshold)
        {
            int w = grid.Spec.Width;
            int h = grid.Spec.Height;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (grid.Temperature[x, y] > threshold)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public void DrainSimEvents(List<ISimEvent> dest)
        {
            if (_pendingClientEvents.Count == 0)
            {
                return;
            }
            dest.AddRange(_pendingClientEvents);
            _pendingClientEvents.Clear();
        }

        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!isPhysicsTick || !_joined)
            {
                return;
            }

            if (input.InteractPickup && !_prevInteractPressed)
            {
                _interactSeq = _interactSeq == ushort.MaxValue ? (ushort)1 : (ushort)(_interactSeq + 1);
                SendSchemaMessage(new InteractCmdMsg { ReqSeq = _interactSeq, ExplicitDropId = input.ExplicitDropId });
            }
            _prevInteractPressed = input.InteractPickup;

            uint seq = _nextInputSeq++;
            uint nowMs = unchecked((uint)Environment.TickCount64);
            PlayerInput wireInput = input;
            if (input.TargetOp != TargetSelectionOp.None)
            {
                _targetOpSeq = input.TargetOpSeq != 0
                    ? input.TargetOpSeq
                    : (byte)((_targetOpSeq % 31) + 1);
                _latchedTargetOp = input.TargetOp;
                _latchedExplicitTargetId = input.ExplicitTargetStableId;
                _targetOpRepeatTicks = 6;
            }
            if (_targetOpRepeatTicks > 0)
            {
                wireInput = wireInput with
                {
                    TargetOp = _latchedTargetOp,
                    TargetOpSeq = _targetOpSeq,
                    ExplicitTargetStableId = _latchedExplicitTargetId
                };
                _targetOpRepeatTicks--;
                if (_targetOpRepeatTicks == 0)
                {
                    _latchedTargetOp = TargetSelectionOp.None;
                    _latchedExplicitTargetId = 0;
                }
            }
            if (input.UseRepairPatch || input.UseNanokit)
            {
                _useRepairSeq = input.UseRepairSeq != 0
                    ? input.UseRepairSeq
                    : (_useRepairSeq == byte.MaxValue ? (byte)1 : (byte)(_useRepairSeq + 1));
                _latchedUseRepairPatch = input.UseRepairPatch;
                _latchedUseNanokit = input.UseNanokit;
                _useRepairRepeatTicks = 6;
            }
            if (_useRepairRepeatTicks > 0)
            {
                wireInput = wireInput with
                {
                    UseRepairPatch = _latchedUseRepairPatch,
                    UseNanokit = _latchedUseNanokit,
                    UseRepairSeq = _useRepairSeq
                };
                _useRepairRepeatTicks--;
                if (_useRepairRepeatTicks == 0)
                {
                    _latchedUseRepairPatch = false;
                    _latchedUseNanokit = false;
                }
            }
            var pkt = new ClientInputPacket(_matchGeneration, seq, nowMs, wireInput, _interactSeq);
            byte[] payload = SnapshotCodec.EncodeClientInput(pkt);
            try
            {
                if (_conn is { IsConnected: true } && payload.Length <= _conn.MaxDatagramSize)
                {
                    _conn.SendDatagram(payload);
                }
            }
            catch
            {
            }

            if (IsCorePvsStale || _awaitingLoadBarrier)
            {
                var staleLocal = LocalContender;
                staleLocal.SnapPreviousPose();
                staleLocal.VelX = 0f;
                staleLocal.VelY = 0f;
                staleLocal.VelZ = 0f;
                staleLocal.Speed = 0f;
                if (_predWalker is { Initialized: true })
                {
                    _predWalker.SnapshotPrev();
                }
                FindActivePodForContender(_localContenderId)?.SnapPreviousPose();
                _podStepAccum = 0f;
                return;
            }

            var localForPre = LocalContender;
            WalkerCheckpoint? preWalker = _predWalker is { Initialized: true }
                ? _predWalker.CaptureCheckpoint()
                : null;
            sbyte preDriveGearSign = localForPre.DriveGearSign;
            float preDriveReversalHoldTimer = localForPre.DriveReversalHoldTimer;
            float preDriveIdleSettleTimer = localForPre.DriveIdleSettleTimer;
            float preDriveDriftSnapTimer = localForPre.DriveDriftSnapTimer;

            if (_unackedInputs.Count >= MaxUnackedInputs)
            {
                _unackedInputs.RemoveAt(0);
            }
            _unackedInputs.Add(new BufferedInput(seq, input, preWalker, preDriveGearSign, preDriveReversalHoldTimer, preDriveIdleSettleTimer, preDriveDriftSnapTimer));

            StepLocalPredictionTick(input, updatePreviousPose: true);
            StepNonLocalReplicatedPods(ArenaSession.FixedDt);
            _physicsPodSteppingActive = true;
            _timeSinceLastPhysicsPodStep = 0f;
            _podStepAccum = 0f;
        }

        public bool RequestEquipCargo(int cargoIndex, string hardpointId)
        {
            if (!_joined) return false;
            SendSchemaMessage(new EquipCargoCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                CargoIndex = cargoIndex,
                HardpointId = hardpointId
            });
            return true;
        }

        public bool RequestJettisonCargo(int cargoIndex)
        {
            if (!_joined || !LocalContender.IsGroundedActive) return false;
            if ((uint)cargoIndex >= (uint)LocalContender.Grid.Cargo.Count) return false;
            SendSchemaMessage(new JettisonModuleCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                IsMounted = false,
                CargoIndex = cargoIndex,
                HardpointId = string.Empty
            });
            return true;
        }

        public bool RequestJettisonMounted(string hardpointId)
        {
            if (!_joined || !LocalContender.IsGroundedActive || string.IsNullOrEmpty(hardpointId)) return false;
            if (!LocalContender.Grid.CanJettisonMounted(hardpointId)) return false;
            SendSchemaMessage(new JettisonModuleCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                IsMounted = true,
                CargoIndex = -1,
                HardpointId = hardpointId
            });
            return true;
        }

        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask)
        {
            if (!_joined || string.IsNullOrEmpty(hardpointId)) return false;
            byte sanitized = WeaponGroupRules.SanitizeGroupMask(groupMask);
            var local = LocalContender;
            if (local.Grid.GetMountedOn(hardpointId) is { } mod && mod.Spec.Kind == HardpointKind.Weapon)
            {
                mod.FireGroupMask = sanitized;
            }
            SendSchemaMessage(new SetWeaponGroupsCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                ActionKind = (byte)WeaponGroupCmdAction.SetModuleMask,
                HardpointId = hardpointId,
                GroupMask = sanitized
            });
            return true;
        }

        public bool RequestToggleChainFireGroup(int groupIndex)
        {
            if (!_joined || (uint)groupIndex >= WeaponGroupRules.GroupCount) return false;
            var local = LocalContender;
            local.ChainFireGroupMask = WeaponGroupRules.SanitizeGroupMask((byte)(local.ChainFireGroupMask ^ WeaponGroupRules.GroupBit(groupIndex)));
            SendSchemaMessage(new SetWeaponGroupsCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                ActionKind = (byte)WeaponGroupCmdAction.ToggleChainFire,
                GroupIndex = groupIndex
            });
            return true;
        }

        public bool RequestAutoAssignWeaponGroups()
        {
            if (!_joined) return false;
            WeaponGroupRules.GenerateWeaponGroups(LocalContender.Grid);
            SendSchemaMessage(new SetWeaponGroupsCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                ActionKind = (byte)WeaponGroupCmdAction.AutoAssign
            });
            return true;
        }

        public void RequestNewMatch(int seed, ArenaMapKind mapKind)
        {
            if (!_joined) return;
            SendSchemaMessage(new NewMatchCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                Seed = seed,
                MapKind = (byte)mapKind
            });
        }

        public bool RequestSetWeatherMode(WeatherMode mode)
        {
            if (!_joined || !Enum.IsDefined(mode)) return false;
            SendSchemaMessage(new SetWeatherModeCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                WeatherMode = (byte)mode
            });
            return true;
        }

        public bool RequestSetEnvironment(WeatherMode weatherMode, TimeOfDayMode timeOfDayMode)
        {
            if (!_joined || !Enum.IsDefined(weatherMode) || !Enum.IsDefined(timeOfDayMode)) return false;
            SendSchemaMessage(new SetWeatherModeCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                WeatherMode = (byte)weatherMode,
                TimeOfDayMode = (byte)timeOfDayMode
            });
            return true;
        }

        public bool SetLobbyReady(bool ready)
        {
            if (!_joined || _viewState.Phase != MatchPhase.Lobby) return false;
            SendSchemaMessage(new LobbyReadyCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                IsReady = ready
            });
            return true;
        }

        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind) =>
            RequestLobbyConfig(seed, mapKind, _lobbyState?.SquadSize ?? 0);

        public bool RequestLobbyConfig(int seed, ArenaMapKind mapKind, byte squadSize)
        {
            if (!_joined || _viewState.Phase != MatchPhase.Lobby) return false;
            SendSchemaMessage(new LobbyConfigCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                Seed = seed,
                MapKind = (byte)mapKind,
                SquadSize = squadSize
            });
            return true;
        }

        public bool RequestLobbySquad(byte targetSquadId)
        {
            if (!_joined || _viewState.Phase != MatchPhase.Lobby) return false;
            SendSchemaMessage(new LobbySquadCmdMsg
            {
                ReqSeq = _nextCmdSeq++,
                TargetSquadId = targetSquadId
            });
            return true;
        }

        public bool RequestLobbyStart()
        {
            if (!_joined || _viewState.Phase != MatchPhase.Lobby) return false;
            SendSchemaMessage(new LobbyStartCmdMsg
            {
                ReqSeq = _nextCmdSeq++
            });
            return true;
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha)
        {
            if (contenderId < 0 || contenderId >= _viewState.Contenders.Count)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }

            if (contenderId == _localContenderId)
            {
                var c = _viewState.Contenders[contenderId];
                float t = Math.Clamp(alpha, 0f, 1f);
                var prevPos = new Vector3(c.PrevX, c.PrevY, c.PrevZ);
                var currPos = new Vector3(c.X, c.Y, c.Z);
                var prevQ = NormalizeQuat(new Quaternion(c.PrevRotX, c.PrevRotY, c.PrevRotZ, c.PrevRotW));
                var currQ = NormalizeQuat(new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));
                if (Quaternion.Dot(prevQ, currQ) < 0f) currQ = -currQ;

                Vector3 basePos = Vector3.Lerp(prevPos, currPos, t);
                Quaternion baseRot = Quaternion.Slerp(prevQ, currQ, t);
                return (
                    basePos + _predErrorPos,
                    NormalizeQuat(_predErrorRot * baseRot),
                    new Vector3(c.VelX, c.VelY, c.VelZ));
            }

            return SamplePoseTimeline(_contenderTimeline[contenderId], _viewState.Contenders[contenderId]);
        }

        public (Vector3 Pos, Quaternion Rot, Vector3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha)
        {
            var list = _viewState.Spectators.Spectators;
            int idx = _viewState.Spectators.ResolveSlotIndex(spectatorId);
            if (idx < 0 || idx >= list.Count || idx >= _spectatorTimeline.Length)
            {
                return (Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            }
            var spec = list[idx];

            var timeline = _spectatorTimeline[idx];
            if (timeline.Count == 0)
            {
                return (
                    new Vector3(spec.X, spec.Y, spec.Z),
                    NormalizeQuat(new Quaternion(spec.CurrRotX, spec.CurrRotY, spec.CurrRotZ, spec.CurrRotW)),
                    new Vector3(spec.VelX, spec.VelY, spec.VelZ));
            }
            return SampleTimelineSamples(timeline);
        }

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out Vector3 pos, out Quaternion rot, out Vector3 vel)
        {
            var pods = _viewState.OrbitalDrop.ActivePods;
            OrbitalPod? pod = null;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodId == podId && pods[i].Phase != OrbitalPodPhase.Popped)
                {
                    pod = pods[i];
                    break;
                }
            }
            if (pod is null)
            {
                pos = default;
                rot = Quaternion.Identity;
                vel = default;
                return false;
            }

            // Strict single pose authority: contender drop pods always delegate to GetInterpolatedContenderPose
            if (pod.PodKind == OrbitalPodKind.Contender &&
                pod.ContenderId >= 0 &&
                pod.ContenderId < _viewState.Contenders.Count)
            {
                var c = _viewState.Contenders[pod.ContenderId];
                var (cPos, cRot, cVel) = GetInterpolatedContenderPose(pod.ContenderId, alpha);
                pos = new Vector3(cPos.X, cPos.Y - c.Grid.Spec.HalfHeight, cPos.Z);
                rot = cRot;
                vel = cVel;
                return true;
            }

            float t = Math.Clamp(alpha, 0f, 1f);
            var prevPos = new Vector3(pod.PrevX, pod.PrevY, pod.PrevZ);
            var currPos = new Vector3(pod.X, pod.Y, pod.Z);
            var prevQ = NormalizeQuat(new Quaternion(pod.PrevRotX, pod.PrevRotY, pod.PrevRotZ, pod.PrevRotW));
            var currQ = NormalizeQuat(new Quaternion(pod.CurrRotX, pod.CurrRotY, pod.CurrRotZ, pod.CurrRotW));
            if (Quaternion.Dot(prevQ, currQ) < 0f) currQ = -currQ;

            Vector3 basePos = Vector3.Lerp(prevPos, currPos, t);
            Quaternion baseRot = Quaternion.Slerp(prevQ, currQ, t);
            Vector3 errPos = _podErrPos.GetValueOrDefault(podId);
            Quaternion errRot = _podErrRot.TryGetValue(podId, out var qErr) ? qErr : Quaternion.Identity;

            pos = basePos + errPos;
            rot = NormalizeQuat(errRot * baseRot);
            vel = new Vector3(pod.VelX, pod.VelY, pod.VelZ);
            return true;
        }

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
        {
            if (isContender && id == _localContenderId)
            {
                if (_predWalker is not null && _predWalker.Initialized)
                {
                    snap = WalkerVisualSnapshot.Interpolate(in _predWalker.PrevSnap, in _predWalker.CurrSnap, alpha);
                    snap.ComPos += _predErrorPos;
                    snap.ComRot = NormalizeQuat(_predErrorRot * snap.ComRot);
                    return true;
                }
                snap = default;
                return false;
            }

            int key = isContender ? id : _viewState.Spectators.ResolveSlotIndex(id);
            var map = isContender ? _contenderWalkerTimelines : _spectatorWalkerTimelines;
            if (!map.TryGetValue(key, out var list) || list.Count == 0)
            {
                snap = default;
                return false;
            }

            if (list.Count == 1 || _renderTime <= list[0].SimTime)
            {
                snap = list[0].Snap;
                return true;
            }

            int last = list.Count - 1;
            if (_renderTime >= list[last].SimTime)
            {
                snap = list[last].Snap;
                return true;
            }

            for (int i = 0; i < last; i++)
            {
                var a = list[i];
                var b = list[i + 1];
                if (_renderTime >= a.SimTime && _renderTime <= b.SimTime)
                {
                    float span = MathF.Max(1e-5f, b.SimTime - a.SimTime);
                    float u = Math.Clamp((_renderTime - a.SimTime) / span, 0f, 1f);
                    snap = WalkerVisualSnapshot.Interpolate(in a.Snap, in b.Snap, u);
                    return true;
                }
            }

            snap = list[last].Snap;
            return true;
        }

        public int CameraDroneCapacity => _remoteDroneCount;

        public int SampleInterpolatedCameraDrones(float alpha, Span<CameraDroneRenderSample> dest)
        {
            if (_remoteDroneCount <= 0 || dest.IsEmpty)
            {
                return 0;
            }

            float queryTime = MathF.Max(_droneClockSec, _latestServerSimTime);
            int written = 0;
            int limit = Math.Min(_remoteDroneCount, dest.Length);
            for (int i = 0; i < _remoteDroneCount && written < limit; i++)
            {
                ref readonly var slot = ref _remoteDrones[i];
                if (!slot.Valid || slot.LocallySuppressedByDestroy || slot.Lifecycle == CameraDroneLifecycle.DestroyedPause)
                {
                    continue;
                }

                Vector3 pos = ComputeRemoteDronePos(in slot, queryTime);
                var shotKind = (slot.Lifecycle == CameraDroneLifecycle.Patrol || slot.Lifecycle == CameraDroneLifecycle.Reentry)
                    ? CameraDroneShotKind.HighEstablishing
                    : (CameraDroneShotKind)(i % 5);
                float fovDeg = CameraDroneSwarm.GetBaseFovForShotKind(shotKind);
                float cosP = MathF.Cos(slot.AuthPitch);
                Vector3 fwd = new(
                    MathF.Sin(slot.AuthYaw) * cosP,
                    MathF.Sin(slot.AuthPitch),
                    MathF.Cos(slot.AuthYaw) * cosP);
                float approxAlt = Math.Clamp(pos.Y - _viewState.Terrain.SampleHeight(pos.X, pos.Z), 10f, 60f);
                float rayDist = fwd.Y < -0.05f ? Math.Clamp(approxAlt / -fwd.Y, 12f, 80f) : 28f;
                Vector3 lookTarget = pos + fwd * rayDist;
                float shotScore = slot.Lifecycle == CameraDroneLifecycle.Tracking
                    ? Math.Clamp(0.45f + (int)slot.Intensity * 0.14f, 0.05f, 1.0f)
                    : (slot.Lifecycle == CameraDroneLifecycle.Patrol ? 0.15f : 0f);

                dest[written++] = new CameraDroneRenderSample(
                    DroneId: (ushort)i,
                    Pos: pos,
                    Vel: slot.AuthVel,
                    Yaw: slot.AuthYaw,
                    Pitch: slot.AuthPitch,
                    Lifecycle: slot.Lifecycle,
                    Intensity: slot.Intensity,
                    HealthQuarter: slot.HealthQuarter,
                    SpotlightOn: slot.SpotlightOn,
                    LookTarget: lookTarget,
                    FovDeg: fovDeg,
                    ShotKind: shotKind,
                    ShotScore: shotScore);
            }
            return written;
        }

        private static Vector3 ComputeRemoteDronePos(in RemoteDroneSlot slot, float queryTime)
        {
            float dt = Math.Clamp(queryTime - slot.AuthTime, 0f, 1.5f);
            return slot.AuthPos + slot.AuthVel * dt + slot.VisualErrPos;
        }

        public ClientRayHit CastStaticWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            if (_predWorld is null)
            {
                return default;
            }

            int ignoreLane = _predBody?.Lane ?? -1;
            var staticHit = _predWorld.CastCapsuleClosest(
                (origin.X, origin.Y, origin.Z),
                radius: 0.02f,
                halfLength: 0f,
                (translation.X, translation.Y, translation.Z),
                ignoreLane: ignoreLane,
                Box3DSoaQueryMask.Static);
            if (staticHit.Hit && ArenaSession.IsStaticWorldStableId(staticHit.StableId))
            {
                return new ClientRayHit(
                    true,
                    staticHit.StableId,
                    new Vector3(staticHit.Point.X, staticHit.Point.Y, staticHit.Point.Z),
                    new Vector3(staticHit.Normal.X, staticHit.Normal.Y, staticHit.Normal.Z),
                    staticHit.Fraction);
            }
            return default;
        }

        public ClientRayHit CastWorldRayClosest(Vector3 origin, Vector3 translation)
        {
            ClientRayHit best = CastStaticWorldRayClosest(origin, translation);
            float bestFrac = best.Hit ? best.Fraction : 1.00001f;

            float len = translation.Length();
            if (len > 1e-5f)
            {
                Vector3 dir = translation / len;
                for (int i = 0; i < _viewState.Contenders.Count; i++)
                {
                    var c = _viewState.Contenders[i];
                    if (!c.Alive || c.Id == _localContenderId || !IsContenderVisible(c.Id))
                    {
                        continue;
                    }
                    var (pos, rot, _) = GetInterpolatedContenderPose(c.Id, 1f);
                    var half = new Vector3(c.Grid.Spec.HalfWidth, ArenaSession.GetPhysicsHalfHeight(c.Grid.Spec), c.Grid.Spec.HalfLength);
                    if (RayIntersectsObb(origin, dir, len, pos, rot, half, out float frac, out Vector3 normal) && frac < bestFrac)
                    {
                        bestFrac = frac;
                        best = new ClientRayHit(true, ArenaSession.ContenderStableIdBase + (ulong)c.Id, origin + translation * frac, normal, frac);
                    }
                }

                for (int i = 0; i < _viewState.Spectators.Spectators.Count; i++)
                {
                    var s = _viewState.Spectators.Spectators[i];
                    if (!s.Alive || !IsSpectatorVisible(s.Id))
                    {
                        continue;
                    }
                    var (pos, rot, _) = GetInterpolatedSpectatorPose(s.Id, 1f);
                    var half = new Vector3(s.Grid.Spec.HalfWidth, ArenaSession.GetPhysicsHalfHeight(s.Grid.Spec), s.Grid.Spec.HalfLength);
                    if (RayIntersectsObb(origin, dir, len, pos, rot, half, out float frac, out Vector3 normal) && frac < bestFrac)
                    {
                        bestFrac = frac;
                        best = new ClientRayHit(true, 3000UL + (ulong)s.Id, origin + translation * frac, normal, frac);
                    }
                }

                if (_remoteDroneCount > 0)
                {
                    float queryTime = MathF.Max(_droneClockSec, _latestServerSimTime);
                    const float rSq = CameraDroneSwarm.HitRadius * CameraDroneSwarm.HitRadius;
                    float bestDist = len * bestFrac;
                    for (int i = 0; i < _remoteDroneCount; i++)
                    {
                        ref readonly var slot = ref _remoteDrones[i];
                        if (!slot.Valid || slot.LocallySuppressedByDestroy || slot.Lifecycle == CameraDroneLifecycle.DestroyedPause)
                        {
                            continue;
                        }
                        Vector3 center = ComputeRemoteDronePos(in slot, queryTime);
                        Vector3 oc = center - origin;
                        float proj = Vector3.Dot(oc, dir);
                        if (proj < -CameraDroneSwarm.HitRadius || proj > bestDist + CameraDroneSwarm.HitRadius)
                        {
                            continue;
                        }
                        float dSq = oc.LengthSquared() - proj * proj;
                        if (dSq > rSq)
                        {
                            continue;
                        }
                        float halfChord = MathF.Sqrt(MathF.Max(0f, rSq - dSq));
                        float tHit = MathF.Max(0f, proj - halfChord);
                        if (tHit < bestDist)
                        {
                            bestDist = tHit;
                            float frac = Math.Clamp(tHit / len, 0f, 1f);
                            bestFrac = frac;
                            Vector3 hitPt = origin + dir * tHit;
                            Vector3 n = hitPt - center;
                            Vector3 norm = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : -dir;
                            best = new ClientRayHit(true, TargetStableIds.ForCameraDrone(i), hitPt, norm, frac);
                        }
                    }
                }
            }

            return best;
        }

        private long CurrentClockUtcMs() =>
            _manualClockUtcMs >= 0
                ? _manualClockUtcMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public void PumpNetwork() =>
            PumpNetworkInternal(CurrentClockUtcMs());

        public void PumpNetwork(long nowUtcMs)
        {
            _manualClockUtcMs = nowUtcMs;
            PumpNetworkInternal(nowUtcMs);
        }

        private static bool IsRpkVerificationFailure(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return false;
            return message.Contains("ApplicationVerificationFailure", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("UntrustedPeer", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("invalid peer certificate", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("RPK trust policy", StringComparison.OrdinalIgnoreCase);
        }

        private void PumpNetworkInternal(long nowUtcMs)
        {
            if (_disposed) return;

            if (!_connectHandled && _connectTask.IsCompleted)
            {
                _connectHandled = true;
                if (_connectTask.IsFaulted)
                {
                    Exception rootEx = _connectTask.Exception?.Flatten().InnerExceptions.FirstOrDefault()
                                       ?? (Exception?)_connectTask.Exception
                                       ?? new InvalidOperationException("QUIC connect failed.");
                    if (_effectivePinnedPeerId.HasValue && IsRpkVerificationFailure(rootEx.Message))
                    {
                        _isRpkPinMismatch = true;
                        _rpkMismatchHostKey = _knownHostKey;
                        _lastError = _knownHostKey is not null
                            ? $"Server identity key changed for {_knownHostKey} (saved pin {_effectivePinnedPeerId.Value.ToHex()[..12]}... mismatch)."
                            : $"Server identity mismatch (expected {_effectivePinnedPeerId.Value.ToHex()[..12]}...).";
                    }
                    else
                    {
                        _lastError ??= rootEx.Message;
                    }
                }
                else if (_connectTask.IsCanceled)
                {
                    _lastError ??= "Connection cancelled";
                }
                else
                {
                    (_conn, _schemaStream) = _connectTask.Result;
                    if (_isTofuFirstUse && _knownHostsStore is not null && !string.IsNullOrWhiteSpace(_knownHostKey))
                    {
                        _knownHostsStore.TryTrustFirstUse(_knownHostKey, _conn.RemotePeerId);
                    }
                    _lastServerPacketUtcMs = nowUtcMs;
                }
            }

            if (_conn is { IsConnected: true } && _schemaStream is not null && !_joinSent)
            {
                _joinSent = true;
                bool hasToken = _authCredentials is { HasToken: true };
                SendSchemaMessage(new JoinReqMsg
                {
                    Callsign = _callsign,
                    ReconnectToken = _reconnectToken,
                    PackedRequestedCosmetics = _packedRequestedCosmetics,
                    RequestCosmeticChallenge = hasToken,
                    MapAssetHash = ResolveLocalSionAssetFingerprint()
                });
            }

            _sameFrameTelemetry = null;
            _sameFrameTelemetryTick = 0;
            LastPredictionTileFlushCount = 0;

            int schemaLoops = 0;
            while (schemaLoops < 256 && _inboundSchemaQueue.TryDequeue(out byte[]? schemaPayload))
            {
                schemaLoops++;
                _lastServerPacketUtcMs = nowUtcMs;
                HandleSchemaFrame(schemaPayload, nowUtcMs);
            }

            if (_conn is not null)
            {
                int dgLoops = 0;
                while (dgLoops < 256 && _conn.TryReceiveDatagram(out byte[] dgPayload))
                {
                    dgLoops++;
                    _lastServerPacketUtcMs = nowUtcMs;
                    if (DebugInboundLatestDropFilter is not null && DebugInboundLatestDropFilter(dgPayload))
                    {
                        continue;
                    }
                    HandleLatestFrame(dgPayload, nowUtcMs);
                }
            }

            _sameFrameTelemetry = null;
            _sameFrameTelemetryTick = 0;

            if (_hasPendingDirtyPredTiles && _predWorld is not null)
            {
                FlushPendingPredictionTiles(maxTilesPerTick: 2);
            }

            if (_manualClockUtcMs < 0)
            {
                nowUtcMs = CurrentClockUtcMs();
            }

            if (_joined && IsConnectionLive && (_viewState.Phase == MatchPhase.Lobby || _awaitingLoadBarrier) && (nowUtcMs - _lastKeepaliveUtcMs) >= 1000)
            {
                _lastKeepaliveUtcMs = nowUtcMs;
                SendSchemaMessage(new ClientKeepaliveMsg
                {
                    ClientSendMs = unchecked((uint)nowUtcMs),
                    LoadedMatchGeneration = _loadedMatchGeneration
                });
            }

            if (_joined && (!IsConnectionLive || (nowUtcMs - _lastServerPacketUtcMs) > ClientDisconnectTimeoutMs))
            {
                _joined = false;
                _lastError ??= "Connection timed out";
                try
                {
                    if (_conn is { IsClosed: false })
                    {
                        _conn.Close(0, _lastError);
                    }
                }
                catch
                {
                }
            }
        }

        private void HandleSchemaFrame(ReadOnlyMemory<byte> payload, long nowUtcMs)
        {
            ISchemaWireMessage msg;
            try
            {
                msg = SnapshotCodec.DeserializeSchemaMessage(payload);
            }
            catch
            {
                return;
            }

            switch (msg)
            {
                case JoinChallengeMsg challenge:
                    if (!_joined &&
                        _authCredentials is { HasToken: true } creds &&
                        challenge.ServerNonce is { Length: CosmeticEntitlementVerifier.ChallengeNonceLength })
                    {
                        JoinChallengeMsg echo;
                        byte[] tokenBytes;
                        byte[] popSig;
                        if (DebugOverrideChallengeResponse is not null)
                        {
                            (echo, tokenBytes, popSig) = DebugOverrideChallengeResponse(challenge);
                        }
                        else
                        {
                            echo = challenge;
                            tokenBytes = creds.RawTokenBytes!;
                            popSig = CosmeticEntitlementVerifier.SignPopChallenge(
                                challenge,
                                tokenBytes,
                                creds.DevicePrivateKeySeed);
                        }
                        DebugOnJoinChallengeAnswered?.Invoke(echo, tokenBytes, popSig);
                        SendSchemaMessage(new JoinReqMsg
                        {
                            Callsign = _callsign,
                            ReconnectToken = _reconnectToken,
                            PackedRequestedCosmetics = _packedRequestedCosmetics,
                            RequestCosmeticChallenge = true,
                            EntitlementTokenBytes = tokenBytes,
                            ChallengePopSignature = popSig,
                            ChallengeEcho = echo,
                            MapAssetHash = ResolveLocalSionAssetFingerprint()
                        });
                    }
                    break;
                case JoinAcceptedMsg accepted:
                    if (!TryValidateInitialMatchStateMapHash(accepted.InitialState, out string? mismatchReason))
                    {
                        _joined = false;
                        _lastError = mismatchReason;
                        DisconnectGracefully(mismatchReason ?? "Sion map asset hash mismatch");
                        break;
                    }
                    _reconnectToken = accepted.ReconnectToken;
                    _localContenderId = accepted.AssignedContenderId;
                    _matchGeneration = accepted.MatchGeneration;
                    ApplyInitialMatchState(accepted.InitialState, accepted.AssignedContenderId);
                    long postApplyUtcMs = CurrentClockUtcMs();
                    _lastServerPacketUtcMs = postApplyUtcMs;
                    _lastCorePvsUtcMs = postApplyUtcMs;
                    _lastKeepaliveUtcMs = postApplyUtcMs;
                    _lastError = null;
                    _joined = true;
                    _everJoined = true;
                    SendSchemaMessage(new ClientKeepaliveMsg { ClientSendMs = unchecked((uint)postApplyUtcMs) });
                    break;
                case JoinRejectedMsg rejected:
                    _joined = false;
                    _lastError = rejected.Reason;
                    break;
                case LeaveMsg leave:
                    _joined = false;
                    _lastError = string.IsNullOrWhiteSpace(leave.Reason) ? "Disconnected by server" : leave.Reason;
                    try
                    {
                        if (_conn is { IsClosed: false })
                        {
                            _conn.Close(0, _lastError);
                        }
                    }
                    catch
                    {
                    }
                    break;
                case SimEventBatchMsg batch:
                    if (batch.MatchGeneration == _matchGeneration || ContainsMatchReset(batch.Events))
                    {
                        ApplyEventBatch(batch);
                    }
                    break;
                case EntitySyncSnapshotMsg sync:
                    ApplyEntitySync(sync);
                    break;
                case LobbySnapshotMsg lobbySnap:
                    if (lobbySnap.MatchGeneration == _matchGeneration)
                    {
                        ApplyLobbySnapshot(lobbySnap.Snapshot);
                    }
                    break;
            }
        }

        private void ApplyLobbySnapshot(LobbySnapshotDto? snapshot)
        {
            _lobbyState = snapshot;
            if (snapshot is null) return;
            if (_viewState.Lobby is not null)
            {
                if (Enum.IsDefined((WeatherMode)snapshot.SelectedWeatherMode))
                {
                    _viewState.Lobby.SelectedWeatherMode = (WeatherMode)snapshot.SelectedWeatherMode;
                }
                if (Enum.IsDefined((TimeOfDayMode)snapshot.SelectedTimeOfDayMode))
                {
                    _viewState.Lobby.SelectedTimeOfDayMode = (TimeOfDayMode)snapshot.SelectedTimeOfDayMode;
                }
            }
            if (snapshot.Weather is not null)
            {
                _viewState.SetWeather(snapshot.Weather);
            }
            for (int i = 0; i < snapshot.Slots.Count && i < _viewState.Contenders.Count; i++)
            {
                var slot = snapshot.Slots[i];
                if (slot.SlotId >= 0 && slot.SlotId < _viewState.Contenders.Count)
                {
                    var c = _viewState.Contenders[slot.SlotId];
                    c.IsHuman = slot.IsHuman;
                    c.SquadId = slot.SquadId;
                    c.Cosmetics = CosmeticCatalog.UnpackWire(slot.PackedCosmetics);
                    if (!string.IsNullOrWhiteSpace(slot.Callsign))
                    {
                        c.Name = slot.Callsign;
                    }
                }
            }
            _connectedHumans = CountHumanContenders();
        }

        private static bool ContainsMatchReset(List<ISimEvent> events)
        {
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i] is MatchResetEvent) return true;
            }
            return false;
        }

        private void HandleLatestFrame(ReadOnlySpan<byte> span, long nowUtcMs)
        {
            if (!_joined || span.IsEmpty) return;

            try
            {
                var kind = (LatestPacketKind)span[0];
                switch (kind)
                {
                    case LatestPacketKind.CorePvs:
                        if (!SnapshotCodec.TryDecodeCorePvs(span, out var core)) return;
                        if (core.MatchGeneration != _matchGeneration || core.SnapshotSeq <= _lastSnapshotSeq) return;
                        _lastSnapshotSeq = core.SnapshotSeq;
                        _lastCorePvsUtcMs = nowUtcMs;
                        ApplyCorePvsSnapshot(core);
                        if (_manualClockUtcMs < 0)
                        {
                            _lastCorePvsUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        }
                        break;
                    case LatestPacketKind.SpectatorOrbitHalf:
                        if (!SnapshotCodec.TryDecodeSpectatorOrbitHalf(span, out var orbit)) return;
                        if (orbit.MatchGeneration != _matchGeneration || orbit.SnapshotSeq < _lastOrbitSeq) return;
                        _lastOrbitSeq = orbit.SnapshotSeq;
                        ApplySpectatorOrbit(orbit);
                        break;
                    case LatestPacketKind.RadarContacts:
                        if (!SnapshotCodec.TryDecodeRadarContacts(span, out var radar)) return;
                        if (radar.MatchGeneration != _matchGeneration || radar.SnapshotSeq < _lastRadarSeq) return;
                        _lastRadarSeq = radar.SnapshotSeq;
                        ApplyRadarContacts(radar);
                        break;
                    case LatestPacketKind.DroneSwarmState:
                        if (!SnapshotCodec.TryDecodeDroneSwarmState(span, out var swarmPkt)) return;
                        if (swarmPkt.MatchGeneration != _matchGeneration || swarmPkt.SnapshotSeq <= _lastDroneSwarmSeq) return;
                        _lastDroneSwarmSeq = swarmPkt.SnapshotSeq;
                        ApplyDroneSwarmState(swarmPkt);
                        break;
                }
            }
            catch
            {
            }
        }

        private void ApplyInitialMatchState(InitialMatchStateDto dto, int localContenderId)
        {
            _localContenderId = localContenderId;
            _matchGeneration = dto.MatchGeneration;
            _lastSnapshotSeq = 0;
            _lastCorePvsSimTick = 0;
            _lastCorePvsDriftSnapTimer = 0f;
            _lastAckedInput = default;
            _sameFrameTelemetry = null;
            _sameFrameTelemetryTick = 0;
            _lastOrbitSeq = 0;
            _lastRadarSeq = 0;
            _lastDroneSwarmSeq = 0;
            _droneClockSec = dto.SimTime;
            _remoteDroneCount = 0;
            Array.Clear(_remoteDrones);
            _interactSeq = 0;
            _prevInteractPressed = false;
            _targetOpSeq = 0;
            _latchedTargetOp = TargetSelectionOp.None;
            _latchedExplicitTargetId = 0;
            _targetOpRepeatTicks = 0;
            _useRepairSeq = 0;
            _latchedUseRepairPatch = false;
            _latchedUseNanokit = false;
            _useRepairRepeatTicks = 0;
            _pendingChassisSwapSnap = false;
            _unackedInputs.Clear();
            _pendingClientEvents.Clear();
            _predErrorPos = Vector3.Zero;
            _predErrorRot = Quaternion.Identity;
            Array.Clear(_lastCombatSpecSeenSeq);
            Array.Clear(_clientTrackDistAccum);
            Array.Clear(_clientTrackPrevX);
            Array.Clear(_clientTrackPrevZ);
            Array.Clear(_clientTrackHasPrev);

            byte initSquadSize = (byte)Math.Clamp((int)dto.SquadSize, 1, 4);
            _viewState = new MatchState(dto.Seed, (ArenaMapKind)dto.MapKind, skipInitialDrop: true, squadSize: initSquadSize, enableCameraDrones: false, buildNavigation: false)
            {
                Time = dto.SimTime,
                Phase = dto.Phase switch
                {
                    1 => MatchPhase.Completed,
                    2 => MatchPhase.Lobby,
                    _ => MatchPhase.Active
                },
                WinnerContenderId = dto.WinnerContenderId
            };
            if (dto.Weather is not null)
            {
                _viewState.SetWeather(dto.Weather);
            }
            if (dto.ContenderSquadIds is { Length: > 0 } squadIds)
            {
                int count = Math.Min(squadIds.Length, _viewState.Contenders.Count);
                for (int i = 0; i < count; i++)
                {
                    _viewState.Contenders[i].SquadId = squadIds[i];
                }
            }
            _lobbyState = _viewState.Phase == MatchPhase.Lobby ? dto.Lobby : null;
            if (_lobbyState is not null)
            {
                for (int i = 0; i < _lobbyState.Slots.Count; i++)
                {
                    var slot = _lobbyState.Slots[i];
                    if (slot.SlotId >= 0 && slot.SlotId < _viewState.Contenders.Count)
                    {
                        _viewState.Contenders[slot.SlotId].SquadId = slot.SquadId;
                    }
                }
            }
            long initClockMs = CurrentClockUtcMs();
            _lastServerPacketUtcMs = initClockMs;
            _lastKeepaliveUtcMs = initClockMs;
            _lastCorePvsUtcMs = initClockMs;
            _hasPendingDirtyPredTiles = false;
            _viewState.Spectators.SetReplicatedFinalCenter(dto.FinalRingCenterX, dto.FinalRingCenterZ);
            _viewState.Spectators.SetReplicatedSafeRadius(dto.SafeRadius);
            _viewState.OrbitalDrop.ApplyReplicatedWaveState(
                dto.CurrentWaveIndex,
                Math.Min(DropWaveConfig.WaveTimes.Length, dto.CurrentWaveIndex + 1),
                dto.RespawnCutoffReached);
            _latestServerSimTime = dto.SimTime;
            _renderTime = Math.Max(0f, dto.SimTime - InterpDelaySec);
            _podStepAccum = 0f;
            _timeSinceLastPhysicsPodStep = 0f;
            _physicsPodSteppingActive = false;
            _podErrPos.Clear();
            _podErrRot.Clear();
            _smoothedHalfRttSec = 0f;
            _hasSmoothedHalfRtt = false;
            _lastRttUpdateSimTime = dto.SimTime;

            if (dto.PersistentScars is { Length: > 0 })
            {
                var snap = ArenaScarLedger.DecompressSnapshot(dto.PersistentScars);
                _viewState.ApplyPersistentScars(snap);
            }

            for (int i = 0; i < dto.TerrainStamps.Count; i++)
            {
                ApplyTerrainStamp(dto.TerrainStamps[i]);
            }

            _viewState.GroundDrops.Clear();
            for (int i = 0; i < dto.GroundDrops.Count; i++)
            {
                var gd = dto.GroundDrops[i];
                var d = _viewState.ApplyReplicatedDropSpawned(
                    gd.Id,
                    gd.X,
                    gd.Z,
                    gd.ChassisId is not null && Catalog.ChassisById.TryGetValue(gd.ChassisId, out var cs) ? cs : null,
                    Catalog.TryGetModule(gd.ModuleId, out var ms) ? ms : null,
                    (FieldRepairKind)gd.RepairKind,
                    gd.IsContested,
                    gd.IsSalvagedWreck,
                    GroundDrop.DequantizeArmorRatio(gd.ArmorRatioByte));
                d.PickedUp = gd.PickedUp;
            }

            for (int i = 0; i < _viewState.Contenders.Count; i++)
            {
                _contenderTimeline[i].Clear();
                _contenderVisible[i] = i == _localContenderId;
                if (i != _localContenderId)
                {
                    var hidden = _viewState.Contenders[i];
                    hidden.X = 0f;
                    hidden.Y = 0f;
                    hidden.Z = 0f;
                    hidden.Kills = 0;
                    hidden.SnapPreviousPose();
                }
            }

            int humans = 0;
            for (int i = 0; i < dto.Contenders.Count; i++)
            {
                var cd = dto.Contenders[i];
                if (cd.Id < 0 || cd.Id >= _viewState.Contenders.Count) continue;
                var c = _viewState.Contenders[cd.Id];
                c.Name = cd.Name;
                c.IsHuman = cd.IsHuman;
                c.SquadId = cd.SquadId;
                if (cd.IsHuman) humans++;
                c.Lifecycle = (ContenderLifecycle)cd.LifecycleByte;
                c.RespawnsRemaining = cd.RespawnsRemaining;
                c.X = cd.X; c.Y = cd.Y; c.Z = cd.Z; c.Yaw = cd.Yaw;
                c.Kills = cd.Kills;
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, cd.Yaw);
                c.CurrRotX = q.X; c.CurrRotY = q.Y; c.CurrRotZ = q.Z; c.CurrRotW = q.W;
                c.SnapPreviousPose();
                ApplyLoadoutToContender(c, cd.Loadout);
                _contenderTimeline[cd.Id].Clear();
                _contenderVisible[cd.Id] = true;
            }
            _connectedHumans = dto.ConnectedHumans > 0 ? dto.ConnectedHumans : Math.Max(1, humans);

            for (int i = 0; i < _viewState.Spectators.Spectators.Count; i++)
            {
                _spectatorTimeline[i].Clear();
                _spectatorVisible[i] = false;
            }

            for (int i = 0; i < dto.Spectators.Count; i++)
            {
                var sd = dto.Spectators[i];
                int sIdx = sd.SlotIndex >= 0 ? sd.SlotIndex : _viewState.Spectators.ResolveSlotIndex(sd.Id);
                if (sIdx < 0 || sIdx >= _viewState.Spectators.Spectators.Count) continue;
                var mounted = new List<(string, string, byte)>(sd.Mounted.Count);
                for (int m = 0; m < sd.Mounted.Count; m++)
                {
                    mounted.Add((sd.Mounted[m].ModuleId, sd.Mounted[m].HardpointId, sd.Mounted[m].FireGroupMask));
                }
                ReplaceReplicatedSpectatorSlot(
                    sIdx,
                    sd.Id,
                    (SpectatorTier)sd.Tier,
                    sd.Stance,
                    targetContenderId: -1,
                    sd.ChassisId,
                    sd.CoreHp,
                    sd.MaxCoreHp,
                    sd.ArmorBytes,
                    mounted,
                    sd.X,
                    sd.Y,
                    sd.Z,
                    sd.Yaw,
                    velX: 0f,
                    velY: 0f,
                    velZ: 0f,
                    sd.InPvs,
                    pushSpawnSample: false);
            }

            _contenderWalkerTimelines.Clear();
            _spectatorWalkerTimelines.Clear();

            RebuildPredictionWorld();
            _viewState.OrbitalDrop.ApplyReplicatedActivePods(dto.ActivePods, QueryLocalDropSurface);

            if (dto.InitialDroneSwarmBlob is { Length: > 0 } droneBlob)
            {
                ushort count = SnapshotCodec.DecodeInitialDroneSwarmBlob(droneBlob, _initialDroneScratch);
                _remoteDroneCount = Math.Min((int)count, CameraDroneSwarm.MaxCapacity);
                for (int i = 0; i < _initialDroneScratch.Count; i++)
                {
                    var rec = _initialDroneScratch[i];
                    if (rec.DroneId >= CameraDroneSwarm.MaxCapacity) continue;
                    _remoteDrones[rec.DroneId] = new RemoteDroneSlot
                    {
                        Valid = true,
                        AuthPos = rec.Pos,
                        AuthVel = rec.Vel,
                        VisualErrPos = Vector3.Zero,
                        AuthYaw = rec.Yaw,
                        AuthPitch = rec.Pitch,
                        AuthTime = dto.SimTime,
                        Lifecycle = rec.Lifecycle,
                        Intensity = rec.Intensity,
                        HealthQuarter = rec.HealthQuarter,
                        SpotlightOn = rec.SpotlightOn,
                        LocallySuppressedByDestroy = false,
                        DestroySuppressedSeq = 0
                    };
                }
            }
        }

        private void RebuildPredictionWorld()
        {
            _predWorld?.Dispose();
            _predWorld = new Box3DSoaWorld(capacity: 256, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            _predTileSync.Reset();
            ArenaSession.BuildStaticArena(_predWorld, _viewState, _predTileSync, warmAllActors: false);
            var local = LocalContender;
            _predBody = null;
            _predWalker = null;
            _predChassisId = string.Empty;

            if (_viewState.Phase != MatchPhase.Lobby)
            {
                SyncPredictionTileWindows(local.X, local.Z, rebuildDirtyResident: true);
                local.TargetHoverAltY = local.Grid.Spec.IsVtol ? (local.Y - local.Grid.Spec.HalfHeight) : 0f;
                var q = NormalizeQuat(new Quaternion(local.CurrRotX, local.CurrRotY, local.CurrRotZ, local.CurrRotW));
                SpawnLocalPredictionBody(new Vector3(local.X, local.Y, local.Z), q, Vector3.Zero, Vector3.Zero);
            }
            if (EnableBackgroundCollisionWarm && _viewState.MapKind == ArenaMapKind.Sion)
            {
                Span<(float X, float Z)> focusPoints = stackalloc (float X, float Z)[1];
                focusPoints[0] = (local.X, local.Z);
                if (_viewState.SionMap?.Ground is { PopulatedTileCount: > 0 } ground)
                {
                    _predTileSync.StartBackgroundCollisionWarm(
                        _viewState.Terrain,
                        _viewState.SionCity?.Catalog,
                        ground,
                        focusPoints);
                }
                else
                {
                    _predTileSync.StartBackgroundCollisionWarm(
                        _viewState.Terrain,
                        _viewState.SionCity?.Catalog,
                        _viewState.SionMap?.Streets,
                        focusPoints);
                }
            }
        }

        private void SpawnLocalPredictionBody(Vector3 pos, Quaternion rot, Vector3 vel, Vector3 angVel)
        {
            if (_predWorld is null) return;
            var local = LocalContender;
            if (!local.IsGroundedActive)
            {
                if (_predBody.HasValue)
                {
                    _predWorld.RemoveBody(_predBody.Value);
                    _predBody = null;
                }
                _predWalker = null;
                _predChassisId = local.Grid.Spec.Id;
                return;
            }

            if (_predBody.HasValue)
            {
                _predWorld.RemoveBody(_predBody.Value);
                _predBody = null;
            }
            if (_predWorld.FreeBodySlots < 8)
            {
                _predWorld.Step(1e-5f, 1);
            }

            var spec = local.Grid.Spec;
            if (spec.IsWalker)
            {
                var qNorm = NormalizeQuat(rot);
                var fwdYaw = Vector3.Transform(Vector3.UnitZ, qNorm);
                float yaw = (fwdYaw.X * fwdYaw.X + fwdYaw.Z * fwdYaw.Z) > 1e-6f ? MathF.Atan2(fwdYaw.X, fwdYaw.Z) : local.Yaw;
                var qYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

                WalkerLocomotion.GetWalkerCapsuleParams(spec, out float capR, out float capHalfL);
                float density = WalkerLocomotion.GetWalkerCapsuleDensity(spec, capR, capHalfL);
                var handle = _predWorld.AddCapsule(
                    ArenaSession.ContenderStableIdBase + (ulong)local.Id,
                    (pos.X, pos.Y, pos.Z),
                    capR,
                    capHalfL,
                    density,
                    (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                    friction: 0.0f,
                    restitution: 0.0f,
                    flags: Box3DSoaBodyFlags.LockAngularX
                         | Box3DSoaBodyFlags.LockAngularZ
                         | Box3DSoaBodyFlags.DisableContactRecycling);
                _predBody = handle;

                _predWorld.SetBodyMotion(
                    handle,
                    linearVelocity: (vel.X, vel.Y, vel.Z),
                    angularVelocity: (0f, angVel.Y, 0f));

                if (_predWalker is null || !string.Equals(_predChassisId, spec.Id, StringComparison.Ordinal))
                {
                    _predWalker = new WalkerState(spec);
                    _predWalker.InitializePose(pos, qYaw, spec.MassKg, _viewState.Terrain, _predWorld, handle.Lane);
                }
                else
                {
                    if (_predWalker.PostStepGrounded && vel.Y > _predWalker.PostStepVelY + 0.65f)
                    {
                        _predWalker.NotifyExternalUpwardImpulse(vel.Y - _predWalker.PostStepVelY);
                    }
                    _predWalker.SyncBodyPoseOnly(pos, qYaw, spec.MassKg);
                }
                _predChassisId = spec.Id;
                return;
            }

            float physHalfH = ArenaSession.GetPhysicsHalfHeight(spec);
            float volume = 8f * spec.HalfWidth * physHalfH * spec.HalfLength;
            float boxDensity = spec.MassKg / MathF.Max(0.1f, volume);

            var boxHandle = _predWorld.AddBox(
                ArenaSession.ContenderStableIdBase + (ulong)local.Id,
                (pos.X, pos.Y, pos.Z),
                (spec.HalfWidth, physHalfH, spec.HalfLength),
                boxDensity,
                (rot.X, rot.Y, rot.Z, rot.W),
                friction: 0.2f,
                restitution: 0.1f);
            _predBody = boxHandle;

            var v = _predWorld.View;
            float mass = v.Mass[boxHandle.Lane];
            if (mass > 0f)
            {
                if (vel.LengthSquared() > 1e-8f)
                {
                    _predWorld.ApplyImpulse(boxHandle.Lane, (vel.X * mass, vel.Y * mass, vel.Z * mass), (pos.X, pos.Y, pos.Z));
                }
                if (angVel.LengthSquared() > 1e-6f)
                {
                    float ix = mass * (physHalfH * physHalfH + spec.HalfLength * spec.HalfLength) / 3f;
                    float iy = mass * (spec.HalfWidth * spec.HalfWidth + spec.HalfLength * spec.HalfLength) / 3f;
                    float iz = mass * (spec.HalfWidth * spec.HalfWidth + physHalfH * physHalfH) / 3f;
                    Vector3 wLocal = Vector3.Transform(angVel, Quaternion.Conjugate(rot));
                    Vector3 lLocal = new(wLocal.X * ix, wLocal.Y * iy, wLocal.Z * iz);
                    Vector3 L = Vector3.Transform(lLocal, rot);
                    Vector3 ortho = MathF.Abs(L.Y) < 0.9f * L.Length() ? Vector3.UnitY : Vector3.UnitX;
                    Vector3 r = Vector3.Cross(L, ortho);
                    if (r.LengthSquared() > 1e-8f)
                    {
                        r = Vector3.Normalize(r);
                        Vector3 j = Vector3.Cross(L, r) * 0.5f;
                        _predWorld.ApplyImpulse(boxHandle.Lane, (j.X, j.Y, j.Z), (pos.X + r.X, pos.Y + r.Y, pos.Z + r.Z));
                        _predWorld.ApplyImpulse(boxHandle.Lane, (-j.X, -j.Y, -j.Z), (pos.X - r.X, pos.Y - r.Y, pos.Z - r.Z));
                    }
                }
            }

            _predWalker = null;
            _predChassisId = spec.Id;
        }

        private DropSurfaceSample QueryLocalDropSurface(float x, float z, float footRadius, float referenceMaxY) =>
            ArenaSession.QueryDropSurface(_viewState, _predWorld, x, z, footRadius, referenceMaxY, tileSync: null);

        private OrbitalPod? FindActivePodForContender(int contenderId)
        {
            var pods = _viewState.OrbitalDrop.ActivePods;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodKind == OrbitalPodKind.Contender && pods[i].ContenderId == contenderId)
                {
                    return pods[i];
                }
            }
            return null;
        }

        private void StepAllReplicatedPods(float dt)
        {
            if (_awaitingLoadBarrier) return;
            var local = LocalContender;
            if (local.IsInDropPod)
            {
                var input = new PlayerInput(
                    local.ThrottleCmd,
                    local.SteerCmd,
                    local.AimX,
                    local.AimZ,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false,
                    AimWorldY: local.AimY,
                    VerticalThrottle: 0f);
                StepLocalPredictionTick(input, updatePreviousPose: true);
            }
            StepNonLocalReplicatedPods(dt);
        }

        private void StepNonLocalReplicatedPods(float dt)
        {
            var pods = _viewState.OrbitalDrop.ActivePods;
            for (int i = pods.Count - 1; i >= 0; i--)
            {
                var pod = pods[i];
                if (pod.PodKind == OrbitalPodKind.Contender && pod.ContenderId == _localContenderId)
                {
                    if (pod.FlightTime > 75f)
                    {
                        _viewState.OrbitalDrop.RemoveActivePodAt(i);
                    }
                    continue;
                }

                pod.SnapPreviousPose();
                pod.AllowFlatRoofLanding = false;
                bool touched = OrbitalDropKinematics.StepPod(
                    pod,
                    dt,
                    _viewState.Terrain,
                    QueryLocalDropSurface,
                    _viewState.FindClearDropPoint,
                    out _,
                    out _);
                if (touched)
                {
                    if (pod.PodKind == OrbitalPodKind.Contender)
                    {
                        // Server CorePvs lifecycle transition owns remote contender pod removal
                        pod.Phase = OrbitalPodPhase.RetroBurn;
                        pod.LastAgl = 0f;
                        pod.VelY = -OrbitalPodPreset.GetContender(_viewState.MapKind).TargetTouchdownSpeed;
                    }
                    else
                    {
                        _podErrPos.Remove(pod.PodId);
                        _podErrRot.Remove(pod.PodId);
                        _viewState.OrbitalDrop.RemoveActivePodAt(i);
                        continue;
                    }
                }
                if (pod.FlightTime > 75f)
                {
                    _podErrPos.Remove(pod.PodId);
                    _podErrRot.Remove(pod.PodId);
                    _viewState.OrbitalDrop.RemoveActivePodAt(i);
                }
            }
        }

        private void StepLocalPredictionTick(in PlayerInput input, bool updatePreviousPose)
        {
            var local = LocalContender;
            if (updatePreviousPose)
            {
                local.SnapPreviousPose();
                if (_predWalker is { Initialized: true })
                {
                    _predWalker.SnapshotPrev();
                }
            }

            if (local.IsInDropPod)
            {
                MatchRules.ApplyHumanInput(_viewState, _localContenderId, input with { InteractPickup = false });
                var localPod = FindActivePodForContender(_localContenderId);
                if (localPod is not null)
                {
                    if (updatePreviousPose)
                    {
                        localPod.SnapPreviousPose();
                    }
                    localPod.AllowFlatRoofLanding = local.IsHuman && _viewState.MapKind == ArenaMapKind.Sion;
                    bool touched = OrbitalDropKinematics.StepPod(
                        localPod,
                        ArenaSession.FixedDt,
                        _viewState.Terrain,
                        QueryLocalDropSurface,
                        _viewState.FindClearDropPoint,
                        out _,
                        out _);
                    if (touched)
                    {
                        localPod.Phase = OrbitalPodPhase.RetroBurn;
                        localPod.LastAgl = 0f;
                        localPod.VelY = -OrbitalPodPreset.GetContender(_viewState.MapKind).TargetTouchdownSpeed;
                    }
                    local.X = localPod.X;
                    local.Y = localPod.Y + local.Grid.Spec.HalfHeight;
                    local.Z = localPod.Z;
                    local.Yaw = localPod.Yaw;
                    local.CurrRotX = localPod.CurrRotX;
                    local.CurrRotY = localPod.CurrRotY;
                    local.CurrRotZ = localPod.CurrRotZ;
                    local.CurrRotW = localPod.CurrRotW;
                    local.VelX = localPod.VelX;
                    local.VelY = localPod.VelY;
                    local.VelZ = localPod.VelZ;
                    local.Speed = MathF.Sqrt(localPod.VelX * localPod.VelX + localPod.VelZ * localPod.VelZ);
                }
                return;
            }

            if (_predWorld is null || !_predBody.HasValue || !local.IsGroundedActive)
            {
                return;
            }

            MatchRules.ApplyHumanInput(_viewState, _localContenderId, input with { InteractPickup = false });
            int subSteps = _viewState.MapKind == ArenaMapKind.Sion ? 1 : ArenaSession.SubStepCount;
            ArenaSession.StepContenderPhysicsDrive(
                local,
                _predWorld,
                _predBody.Value,
                _viewState.Terrain,
                _viewState.MapKind,
                _predWalker,
                ArenaSession.FixedDt,
                injectEngineHeat: false,
                _viewState.SionMap?.Streets,
                _viewState.SionCity,
                _viewState.SionMap);
            SyncPredictionTileWindows(local.X, local.Z, rebuildDirtyResident: false);
            _predWorld.Step(ArenaSession.FixedDt, subSteps);
            bool hasPredHf = _predTileSync.HasResidentHeightfieldAt(
                _viewState.Terrain,
                _predWorld.View.PositionX[_predBody.Value.Lane],
                _predWorld.View.PositionZ[_predBody.Value.Lane]);
            ArenaSession.EnforceGroundAndIntactBuildingContainmentForBody(
                _predWorld,
                _predBody.Value,
                local.Grid.Spec,
                _viewState.Terrain,
                _viewState.SionCity,
                _predWalker,
                hasPredHf,
                allowStaticFloorClamp: local.Grid.Spec.IsVtol);
            if (local.Grid.Spec.IsWalker && _predWalker is not null)
            {
                float predMass = _predWorld.View.Mass[_predBody.Value.Lane];
                if (predMass > 0f)
                {
                    WalkerLocomotion.PostStepWalker(
                        _predWalker,
                        local.Grid,
                        _viewState.Terrain,
                        _predWorld,
                        _predBody.Value,
                        predMass,
                        ArenaSession.FixedDt);
                }
            }
            ArenaSession.SyncContenderPoseFromLane(local, _predWorld.View, _predBody.Value.Lane, _predWalker);
        }

        internal void ApplyCorePvsSnapshot(DecodedCorePvsSnapshot pkt)
        {
            _viewState.Time = pkt.SimTime;
            if (_viewState.Phase == MatchPhase.Lobby && pkt.Phase != MatchPhase.Lobby)
            {
                _lobbyState = null;
            }
            _viewState.Phase = pkt.Phase;
            _awaitingLoadBarrier = pkt.AwaitingLoadBarrier;
            _viewState.WinnerContenderId = pkt.WinnerContenderId;
            _viewState.Spectators.SetReplicatedSafeRadius(pkt.SafeRadius);
            _localDetectedByCount = pkt.DetectedByCount;
            _latestServerSimTime = MathF.Max(_latestServerSimTime, pkt.SimTime);
            if (pkt.SimTime > _droneClockSec + 0.05f || pkt.SimTime < _droneClockSec - 0.5f)
            {
                _droneClockSec = pkt.SimTime;
            }

            float wallHalfRttSec = 0f;
            if (pkt.EchoSendMs != 0)
            {
                uint nowMs = unchecked((uint)Environment.TickCount64);
                int rtt = (int)unchecked(nowMs - pkt.EchoSendMs);
                if (rtt >= 0 && rtt < 5000)
                {
                    _pingMs = _pingMs == 0 ? rtt : (int)(_pingMs * 0.7f + rtt * 0.3f);
                    wallHalfRttSec = Math.Clamp(rtt * 0.0005f, 0f, 0.15f);
                }
            }

            var local = LocalContender;
            var prevLocalLifecycle = local.Lifecycle;
            bool wasLocalAlive = local.Alive;
            local.Lifecycle = pkt.LocalLifecycle;
            int nextWaveIdx = pkt.RespawnCutoffReached
                ? DropWaveConfig.WaveTimes.Length
                : Math.Min(DropWaveConfig.WaveTimes.Length, pkt.CurrentWaveIndex + 1);
            _viewState.OrbitalDrop.ApplyReplicatedWaveState(pkt.CurrentWaveIndex, nextWaveIdx, pkt.RespawnCutoffReached);
            if (local.Lifecycle != ContenderLifecycle.Deploying)
            {
                _viewState.OrbitalDrop.CancelContenderPod(local.Id, emitEvent: false);
            }
            local.InArcWeaponCount = pkt.InArcWeapons;
            local.OutOfArcWeaponCount = pkt.OutOfArcWeapons;
            local.DisabledWeaponCount = pkt.DisabledWeapons;
            local.AllWeaponsOutOfArc = pkt.AllWeaponsOutOfArc;
            local.MaxThermalRatio = pkt.LocalMaxThermalRatio;
            local.ActiveHoTRemainingSec = pkt.LocalHoTRemainingSec;
            var repHoTKind = (FieldRepairKind)((pkt.LocalHoTStatePacked >> 6) & 0x03);
            local.ActiveHoTKind = repHoTKind is FieldRepairKind.SlowPatch or FieldRepairKind.InstantCoreKit && pkt.LocalHoTRemainingSec > 0f
                ? repHoTKind
                : FieldRepairKind.None;
            local.ActiveHoTPauseSec = local.ActiveHoTKind == FieldRepairKind.InstantCoreKit
                ? (pkt.LocalHoTStatePacked & 0x3F) * 0.05f
                : 0f;
            local.StoredNanokits = (byte)Math.Clamp((pkt.LocalStoredRepairPacked >> 4) & 0x0F, 0, MatchState.MaxStoredNanokits);
            local.StoredRepairPatches = (byte)Math.Clamp(pkt.LocalStoredRepairPacked & 0x0F, 0, MatchState.MaxStoredRepairPatches);
            local.ChassisSwapChannelSec = (pkt.LocalChassisSwapProgressByte / 255f) * MatchState.ChassisSwapChannelDurationSec;
            var repChannelKind = (FieldRepairKind)((pkt.LocalRepairChannelPacked >> 6) & 0x03);
            local.RepairChannelKind = repChannelKind is FieldRepairKind.SlowPatch or FieldRepairKind.InstantCoreKit
                ? repChannelKind
                : FieldRepairKind.None;
            float repChannelDur = MatchState.GetRepairChannelDurationSec(local.RepairChannelKind);
            local.RepairChannelElapsedSec = (local.RepairChannelKind != FieldRepairKind.None && repChannelDur > 0f)
                ? ((pkt.LocalRepairChannelPacked & 0x3F) / 63f) * repChannelDur
                : 0f;
            uint prevCorePvsSimTick = _lastCorePvsSimTick;
            ApplyReplicatedTargetLockFromCorePvs(local, pkt);
            if (!pkt.LocalAlive && local.Grid.CoreHp > 0f)
            {
                local.Grid.ApplyReplicatedDamage(0, 0, 0f, local.Grid.Temperature[0, 0], 0f, local.Grid.HitSequence + 1);
            }
            else if (!wasLocalAlive && pkt.LocalAlive && pkt.LocalLifecycle == ContenderLifecycle.Deploying && local.Grid.IsDestroyed)
            {
                EnsureStarterBuggyFallbackForRespawn(local, pkt.LocalCoreHp);
                local.LastDeathRecap = null;
            }
            else if (pkt.LocalAlive && local.Grid.CoreHp <= 0f)
            {
                local.Grid.ApplyReplicatedDamage(0, 0, local.Grid.Armor[0, 0], local.Grid.Temperature[0, 0], pkt.LocalCoreHp, local.Grid.HitSequence);
                local.LastDeathRecap = null;
            }
            else if (pkt.LocalAlive && local.Grid.CoreHp > 0f && pkt.LocalCoreHp > local.Grid.CoreHp + 0.05f)
            {
                local.Grid.ApplyReplicatedCoreHp(pkt.LocalCoreHp);
            }
            if (pkt.LocalAlive && local.LastDeathRecap is not null)
            {
                local.LastDeathRecap = null;
            }
            local.Grid.ApplyReplicatedThermal(
                pkt.LocalCellTempsQuantized,
                pkt.LocalMountedTemps,
                pkt.LocalMountedCooldowns,
                pkt.LocalMountedThermalLocked);

            // Option M Reconciliation for local contender
            Vector3 oldStepDeltaPos = new(local.X - local.PrevX, local.Y - local.PrevY, local.Z - local.PrevZ);
            Quaternion oldPrevQ = NormalizeQuat(new Quaternion(local.PrevRotX, local.PrevRotY, local.PrevRotZ, local.PrevRotW));
            Quaternion currQ = NormalizeQuat(new Quaternion(local.CurrRotX, local.CurrRotY, local.CurrRotZ, local.CurrRotW));
            if (Quaternion.Dot(oldPrevQ, currQ) < 0f) oldPrevQ = -oldPrevQ;
            Quaternion oldInvStepLocalRot = NormalizeQuat(Quaternion.Inverse(currQ) * oldPrevQ);

            Vector3 prevVisPos = new Vector3(local.X, local.Y, local.Z) + _predErrorPos;
            Quaternion prevVisRot = NormalizeQuat(_predErrorRot * currQ);

            bool chassisChanged = !string.Equals(_predChassisId, local.Grid.Spec.Id, StringComparison.Ordinal);
            bool hadSavedPrevSnap = _predWalker is { Initialized: true };
            WalkerVisualSnapshot savedPrevSnap = hadSavedPrevSnap ? _predWalker!.PrevSnap : default;
            float preSnapshotDriftSnapTimer = local.DriveDriftSnapTimer;

            // Discard acked inputs
            int removeCount = 0;
            while (removeCount < _unackedInputs.Count && _unackedInputs[removeCount].Seq <= pkt.AckedInputSeq)
            {
                _lastAckedInput = _unackedInputs[removeCount].Input;
                removeCount++;
            }
            if (removeCount > 0)
            {
                _unackedInputs.RemoveRange(0, removeCount);
            }
            if ((!wasLocalAlive && pkt.LocalAlive) ||
                !pkt.LocalAlive ||
                chassisChanged ||
                _pendingChassisSwapSnap ||
                (local.Lifecycle == ContenderLifecycle.Deploying && prevLocalLifecycle != ContenderLifecycle.Deploying))
            {
                _lastCorePvsDriftSnapTimer = 0f;
                _lastAckedInput = default;
            }

            // Update heavily EMA-smoothed half-RTT (combines wall-clock echo and acked input queue half-RTT)
            float queueHalfRttSec = Math.Clamp(_unackedInputs.Count * ArenaSession.FixedDt * 0.5f, 0f, 0.15f);
            float sampleHalfRttSec = MathF.Max(wallHalfRttSec, queueHalfRttSec);
            if (!_hasSmoothedHalfRtt)
            {
                _smoothedHalfRttSec = sampleHalfRttSec;
                _hasSmoothedHalfRtt = true;
                _lastRttUpdateSimTime = pkt.SimTime;
            }
            else
            {
                float dtRtt = Math.Clamp(pkt.SimTime - _lastRttUpdateSimTime, 0.01f, 0.25f);
                float ema = 1f - MathF.Exp(-dtRtt / HalfRttEmaTauSec);
                _smoothedHalfRttSec += (sampleHalfRttSec - _smoothedHalfRttSec) * ema;
                _lastRttUpdateSimTime = pkt.SimTime;
            }

            bool hasReplayBase = !chassisChanged && !_pendingChassisSwapSnap && _unackedInputs.Count > 0;
            WalkerCheckpoint? replayBaseWalker = hasReplayBase
                ? _unackedInputs[0].PreWalker
                : null;
            sbyte replayBaseGearSign = hasReplayBase ? _unackedInputs[0].PreDriveGearSign : (sbyte)0;
            float replayBaseReversalHold = hasReplayBase ? _unackedInputs[0].PreDriveReversalHoldTimer : 0f;
            float replayBaseIdleSettle = hasReplayBase ? _unackedInputs[0].PreDriveIdleSettleTimer : 0f;
            float replayBaseDriftSnap = hasReplayBase ? _unackedInputs[0].PreDriveDriftSnapTimer : 0f;

            // Snap single-body physics state to authoritative snapshot
            local.X = pkt.LocalPos.X;
            local.Y = pkt.LocalPos.Y;
            local.Z = pkt.LocalPos.Z;
            local.CurrRotX = pkt.LocalRot.X;
            local.CurrRotY = pkt.LocalRot.Y;
            local.CurrRotZ = pkt.LocalRot.Z;
            local.CurrRotW = pkt.LocalRot.W;
            local.VelX = pkt.LocalVel.X;
            local.VelY = pkt.LocalVel.Y;
            local.VelZ = pkt.LocalVel.Z;
            local.TargetHoverAltY = pkt.LocalTargetHoverAltY;
            local.IsScrambling = pkt.LocalIsScrambling;
            if (pkt.Phase != MatchPhase.Lobby)
            {
                SyncPredictionTileWindows(local.X, local.Z, rebuildDirtyResident: false);
                SpawnLocalPredictionBody(pkt.LocalPos, pkt.LocalRot, pkt.LocalVel, pkt.LocalAngVel);
            }

            bool isLocalDeploying = local.Lifecycle == ContenderLifecycle.Deploying;
            if (isLocalDeploying)
            {
                local.DriveGearSign = 0;
                local.DriveReversalHoldTimer = 0f;
                local.DriveIdleSettleTimer = 0f;
                _lastCorePvsDriftSnapTimer = 0f;
                local.DriveDriftSnapTimer = 0f;
                var localPod = FindActivePodForContender(local.Id);
                var qPod = NormalizeQuat(pkt.LocalRot);
                var fwdPod = Vector3.Transform(Vector3.UnitZ, qPod);
                float yawPod = MathF.Atan2(fwdPod.X, fwdPod.Z);
                float podY = pkt.LocalPos.Y - local.Grid.Spec.HalfHeight;
                var surfSample = QueryLocalDropSurface(pkt.LocalPos.X, pkt.LocalPos.Z, OrbitalPodPreset.GetContender(_viewState.MapKind).PodFootRadius, podY + 1.0f);
                float terrainY = _viewState.Terrain.SampleHeight(pkt.LocalPos.X, pkt.LocalPos.Z);
                float surfY = surfSample.IsBuildingRoof ? MathF.Max(terrainY, surfSample.SurfaceY) : terrainY;
                float agl = MathF.Max(0f, podY - surfY);

                if (localPod is null)
                {
                    localPod = _viewState.OrbitalDrop.SynthesizeReplicatedContenderPod(
                        local.Id,
                        pkt.LocalPos.X, podY, pkt.LocalPos.Z,
                        pkt.LocalVel.X, pkt.LocalVel.Y, pkt.LocalVel.Z,
                        qPod, yawPod, pkt.LocalPodPhase, agl);
                    localPod.Chassis = local.Grid.Spec;
                }
                else
                {
                    localPod.X = pkt.LocalPos.X;
                    localPod.Y = podY;
                    localPod.Z = pkt.LocalPos.Z;
                    localPod.VelX = pkt.LocalVel.X;
                    localPod.VelY = pkt.LocalVel.Y;
                    localPod.VelZ = pkt.LocalVel.Z;
                    localPod.CurrRotX = qPod.X;
                    localPod.CurrRotY = qPod.Y;
                    localPod.CurrRotZ = qPod.Z;
                    localPod.CurrRotW = qPod.W;
                    localPod.Yaw = yawPod;
                    localPod.Phase = pkt.LocalPodPhase;
                    localPod.LastAgl = agl;
                    localPod.Chassis = local.Grid.Spec;
                }

                if (_unackedInputs.Count > 0)
                {
                    var latestInput = _unackedInputs[_unackedInputs.Count - 1].Input;
                    MatchRules.ApplyHumanInput(_viewState, _localContenderId, latestInput with { InteractPickup = false });
                }

                // Project drop pod forward continuously by EMA-smoothed half-RTT (immune to discrete unacked-queue tick quantization)
                float savedFlightTime = localPod.FlightTime;
                float savedBurnElapsed = localPod.BurnElapsed;
                float savedScorch = localPod.Scorch;
                float savedHeatGlow = localPod.HeatGlow;

                float projSec = _awaitingLoadBarrier ? 0f : Math.Clamp(_smoothedHalfRttSec, 0f, 0.15f);
                localPod.AllowFlatRoofLanding = local.IsHuman && _viewState.MapKind == ArenaMapKind.Sion;
                int wholeTicks = (int)(projSec / ArenaSession.FixedDt);
                float remSec = projSec - wholeTicks * ArenaSession.FixedDt;
                for (int t = 0; t < wholeTicks; t++)
                {
                    StepProjectedLocalPod(localPod, ArenaSession.FixedDt);
                }
                if (remSec > 1e-4f)
                {
                    StepProjectedLocalPod(localPod, remSec);
                }

                localPod.FlightTime = savedFlightTime;
                localPod.BurnElapsed = savedBurnElapsed;
                localPod.Scorch = savedScorch;
                localPod.HeatGlow = savedHeatGlow;

                local.X = localPod.X;
                local.Y = localPod.Y + local.Grid.Spec.HalfHeight;
                local.Z = localPod.Z;
                local.Yaw = localPod.Yaw;
                local.CurrRotX = localPod.CurrRotX;
                local.CurrRotY = localPod.CurrRotY;
                local.CurrRotZ = localPod.CurrRotZ;
                local.CurrRotW = localPod.CurrRotW;
                local.VelX = localPod.VelX;
                local.VelY = localPod.VelY;
                local.VelZ = localPod.VelZ;
                local.Speed = MathF.Sqrt(localPod.VelX * localPod.VelX + localPod.VelZ * localPod.VelZ);
            }
            else
            {
                int simTickDelta = (prevCorePvsSimTick > 0 && pkt.SimTick > prevCorePvsSimTick)
                    ? (int)(pkt.SimTick - prevCorePvsSimTick)
                    : 0;
                int unpredictedServerTicks = Math.Max(0, simTickDelta - removeCount);

                if (hasReplayBase)
                {
                    if (pkt.LocalIsScrambling)
                    {
                        local.DriveGearSign = 0;
                        local.DriveReversalHoldTimer = 0f;
                        local.DriveIdleSettleTimer = 0f;
                        _lastCorePvsDriftSnapTimer = 0f;
                        local.DriveDriftSnapTimer = 0f;
                    }
                    else if (pkt.LocalDriveGearState != 3)
                    {
                        local.DriveGearSign = pkt.LocalDriveGearState == 1 ? (sbyte)1 : (pkt.LocalDriveGearState == 2 ? (sbyte)-1 : (sbyte)0);
                        local.DriveReversalHoldTimer = 0f;
                        local.DriveIdleSettleTimer = replayBaseGearSign == local.DriveGearSign ? replayBaseIdleSettle : 0f;
                        float baseDriftSnap = removeCount > 0 ? replayBaseDriftSnap : _lastCorePvsDriftSnapTimer;
                        _lastCorePvsDriftSnapTimer = AdvanceCorePvsDriftSnapTimer(local, pkt, baseDriftSnap, unpredictedServerTicks);
                        local.DriveDriftSnapTimer = local.IsGroundedActive ? _lastCorePvsDriftSnapTimer : 0f;
                    }
                    else
                    {
                        local.DriveGearSign = 0;
                        local.DriveIdleSettleTimer = 0f;
                        _lastCorePvsDriftSnapTimer = 0f;
                        local.DriveDriftSnapTimer = 0f;
                        local.DriveReversalHoldTimer = replayBaseReversalHold > 0f
                            ? replayBaseReversalHold
                            : Math.Clamp(0.14f + 0.045f * (local.Grid.Spec.MassKg / 1000f), 0.16f, 0.36f) * 0.5f;
                    }
                }
                else if (!local.IsGroundedActive || chassisChanged || _pendingChassisSwapSnap || pkt.LocalIsScrambling)
                {
                    local.DriveGearSign = 0;
                    local.DriveReversalHoldTimer = 0f;
                    local.DriveIdleSettleTimer = 0f;
                    _lastCorePvsDriftSnapTimer = 0f;
                    local.DriveDriftSnapTimer = 0f;
                }
                else
                {
                    switch (pkt.LocalDriveGearState)
                    {
                        case 1:
                            local.DriveGearSign = 1;
                            local.DriveReversalHoldTimer = 0f;
                            local.DriveIdleSettleTimer = 0f;
                            break;
                        case 2:
                            local.DriveGearSign = -1;
                            local.DriveReversalHoldTimer = 0f;
                            local.DriveIdleSettleTimer = 0f;
                            break;
                        case 3:
                            local.DriveGearSign = 0;
                            local.DriveIdleSettleTimer = 0f;
                            if (local.DriveReversalHoldTimer <= 0f)
                            {
                                local.DriveReversalHoldTimer = Math.Clamp(0.14f + 0.045f * (local.Grid.Spec.MassKg / 1000f), 0.16f, 0.36f) * 0.5f;
                            }
                            break;
                        default:
                            local.DriveGearSign = 0;
                            local.DriveReversalHoldTimer = 0f;
                            local.DriveIdleSettleTimer = 0f;
                            break;
                    }

                    float baseDriftSnap = removeCount > 0 ? preSnapshotDriftSnapTimer : _lastCorePvsDriftSnapTimer;
                    _lastCorePvsDriftSnapTimer = AdvanceCorePvsDriftSnapTimer(local, pkt, baseDriftSnap, unpredictedServerTicks);
                    local.DriveDriftSnapTimer = _lastCorePvsDriftSnapTimer;
                }

                if (replayBaseWalker is { } baseCp &&
                    _predWalker is { Initialized: true } &&
                    baseCp.GeomLegCount == _predWalker.Geom.LegCount &&
                    MathF.Abs(baseCp.GeomScale - _predWalker.GeomScale) < 1e-4f)
                {
                    _predWalker.RestoreCheckpoint(in baseCp);
                    _predWalker.SyncBodyPoseOnly(pkt.LocalPos, pkt.LocalRot, local.Grid.Spec.MassKg);
                    if (pkt.LocalIsScrambling)
                    {
                        _predWalker.IsScrambling = true;
                        _predWalker.PendingExternalImpulse = false;
                        _predWalker.PreStepHadUpwardImpulse = false;
                        _predWalker.InExternalBlastArc = false;
                        _predWalker.BlastArcMaxVy = 0f;
                        _predWalker.Grounded = true;
                        _predWalker.WasGrounded = true;
                        _predWalker.IsAirborne = false;
                        _predWalker.WasAirborne = false;
                        _predWalker.PostStepVelY = pkt.LocalVel.Y;
                        _predWalker.PostStepGrounded = true;
                    }
                }

                // Replay unacked inputs, or sync idle walker state cleanly on server post-blast reconciliation
                if (_unackedInputs.Count > 0)
                {
                    for (int i = 0; i < _unackedInputs.Count; i++)
                    {
                        _unackedInputs[i] = _unackedInputs[i] with { PreDriveDriftSnapTimer = local.DriveDriftSnapTimer };
                        StepLocalPredictionTick(_unackedInputs[i].Input, updatePreviousPose: false);
                    }
                }
                else if (local.IsGroundedActive && local.Grid.Spec.IsWalker && _predWalker is not null)
                {
                    _predWalker.SyncIdleReconciledPose(
                        pkt.LocalPos,
                        pkt.LocalRot,
                        pkt.LocalVel,
                        local.Grid.Spec.MassKg,
                        _viewState.Terrain,
                        _predWorld,
                        isScrambling: pkt.LocalIsScrambling);
                }
            }

            Vector3 newPredPos = new(local.X, local.Y, local.Z);
            Quaternion newPredRot = NormalizeQuat(new Quaternion(local.CurrRotX, local.CurrRotY, local.CurrRotZ, local.CurrRotW));

            Vector3 deltaPos = prevVisPos - newPredPos;
            Quaternion deltaRot = NormalizeQuat(prevVisRot * Quaternion.Inverse(newPredRot));
            if (deltaRot.W < 0f) deltaRot = -deltaRot;

            bool isContinuousTouchdown =
                prevLocalLifecycle == ContenderLifecycle.Deploying &&
                local.Lifecycle == ContenderLifecycle.Active;
            bool hardSnap =
                !pkt.LocalAlive ||
                !wasLocalAlive ||
                (!isContinuousTouchdown && prevLocalLifecycle != local.Lifecycle) ||
                (!local.IsGroundedActive && !local.IsInDropPod) ||
                chassisChanged ||
                _pendingChassisSwapSnap ||
                deltaPos.Length() > HardSnapThresholdM;
            if (hardSnap)
            {
                _predErrorPos = Vector3.Zero;
                _predErrorRot = Quaternion.Identity;
                _pendingChassisSwapSnap = false;
                if ((uint)_localContenderId < (uint)_clientTrackHasPrev.Length)
                {
                    _clientTrackHasPrev[_localContenderId] = false;
                    _clientTrackDistAccum[_localContenderId] = 0f;
                }
                local.SnapPreviousPose();
                if (local.IsInDropPod && FindActivePodForContender(local.Id) is { } lp)
                {
                    lp.SnapPreviousPose();
                }
                if (_predWalker is { Initialized: true })
                {
                    if (local.IsGroundedActive && !chassisChanged && deltaPos.Length() > HardSnapThresholdM)
                    {
                        _predWalker.InitializePose(newPredPos, newPredRot, local.Grid.Spec.MassKg, _viewState.Terrain, _predWorld, _predBody?.Lane ?? -1);
                    }
                    _predWalker.SnapshotPrev();
                }
            }
            else
            {
                _predErrorPos = deltaPos;
                _predErrorRot = deltaRot;
                // Preserve exact visual continuity across [0, 1] alpha by shifting PrevPos/PrevRot with old step delta
                local.PrevX = local.X - oldStepDeltaPos.X;
                local.PrevY = local.Y - oldStepDeltaPos.Y;
                local.PrevZ = local.Z - oldStepDeltaPos.Z;
                Quaternion shiftedPrevRot = NormalizeQuat(newPredRot * oldInvStepLocalRot);
                local.PrevRotX = shiftedPrevRot.X;
                local.PrevRotY = shiftedPrevRot.Y;
                local.PrevRotZ = shiftedPrevRot.Z;
                local.PrevRotW = shiftedPrevRot.W;
                if (local.IsInDropPod && FindActivePodForContender(local.Id) is { } lp)
                {
                    lp.PrevX = local.PrevX;
                    lp.PrevY = local.PrevY - local.Grid.Spec.HalfHeight;
                    lp.PrevZ = local.PrevZ;
                    lp.PrevRotX = shiftedPrevRot.X;
                    lp.PrevRotY = shiftedPrevRot.Y;
                    lp.PrevRotZ = shiftedPrevRot.Z;
                    lp.PrevRotW = shiftedPrevRot.W;
                }
                if (_predWalker is { Initialized: true } && hadSavedPrevSnap)
                {
                    _predWalker.PrevSnap = savedPrevSnap;
                }
            }

            // Remote contenders in PVS
            for (int i = 0; i < MatchState.ContenderCount; i++)
            {
                if (i == _localContenderId)
                {
                    _contenderVisible[i] = true;
                    continue;
                }
                bool inPvs = (pkt.ContenderPvsMask & (1 << i)) != 0;
                _contenderVisible[i] = inPvs;
                if (!inPvs)
                {
                    _contenderTimeline[i].Clear();
                    _contenderWalkerTimelines.Remove(i);
                    _viewState.OrbitalDrop.CancelContenderPod(i, emitEvent: false);
                    _clientTrackHasPrev[i] = false;
                    _clientTrackDistAccum[i] = 0f;
                }
            }

            for (int i = 0; i < pkt.Contenders.Count; i++)
            {
                var nc = pkt.Contenders[i];
                if (nc.SlotId == _localContenderId || nc.SlotId >= _viewState.Contenders.Count) continue;
                var c = _viewState.Contenders[nc.SlotId];
                bool wasRemoteAlive = c.Alive;
                c.IsHuman = nc.IsHuman;
                c.Lifecycle = nc.Lifecycle;
                if (!wasRemoteAlive && nc.Alive && nc.Lifecycle == ContenderLifecycle.Deploying && c.Grid.IsDestroyed)
                {
                    EnsureStarterBuggyFallbackForRespawn(c);
                }
                if (nc.Lifecycle != ContenderLifecycle.Deploying)
                {
                    _viewState.OrbitalDrop.CancelContenderPod(c.Id, emitEvent: false);
                }
                else
                {
                    OrbitalPod? pod = null;
                    var pods = _viewState.OrbitalDrop.ActivePods;
                    for (int p = 0; p < pods.Count; p++)
                    {
                        if (pods[p].PodKind == OrbitalPodKind.Contender && pods[p].ContenderId == c.Id)
                        {
                            pod = pods[p];
                            break;
                        }
                    }

                    float targetY = nc.Pos.Y - c.Grid.Spec.HalfHeight;
                    var qRemote = NormalizeQuat(nc.Rot);
                    var fwdRemote = Vector3.Transform(Vector3.UnitZ, qRemote);
                    float yaw = MathF.Atan2(fwdRemote.X, fwdRemote.Z);
                    var phase = nc.PodRetroBurn ? OrbitalPodPhase.RetroBurn : OrbitalPodPhase.Freefall;
                    var surf = QueryLocalDropSurface(nc.Pos.X, nc.Pos.Z, OrbitalPodPreset.GetContender(_viewState.MapKind).PodFootRadius, targetY + 1.0f);
                    float ty = _viewState.Terrain.SampleHeight(nc.Pos.X, nc.Pos.Z);
                    float sy = surf.IsBuildingRoof ? MathF.Max(ty, surf.SurfaceY) : ty;
                    float agl = MathF.Max(0f, targetY - sy);

                    if (pod is null)
                    {
                        _viewState.OrbitalDrop.SynthesizeReplicatedContenderPod(
                            c.Id, nc.Pos.X, targetY, nc.Pos.Z,
                            nc.Vel.X, nc.Vel.Y, nc.Vel.Z,
                            qRemote, yaw, phase, agl);
                    }
                    else
                    {
                        float errSq = (pod.X - nc.Pos.X) * (pod.X - nc.Pos.X)
                                    + (pod.Y - targetY) * (pod.Y - targetY)
                                    + (pod.Z - nc.Pos.Z) * (pod.Z - nc.Pos.Z);
                        pod.X = nc.Pos.X;
                        pod.Y = targetY;
                        pod.Z = nc.Pos.Z;
                        pod.VelX = nc.Vel.X;
                        pod.VelY = nc.Vel.Y;
                        pod.VelZ = nc.Vel.Z;
                        pod.CurrRotX = qRemote.X;
                        pod.CurrRotY = qRemote.Y;
                        pod.CurrRotZ = qRemote.Z;
                        pod.CurrRotW = qRemote.W;
                        pod.Yaw = yaw;
                        pod.Phase = phase;
                        pod.LastAgl = agl;
                        if (nc.Snap || errSq > HardSnapThresholdM * HardSnapThresholdM)
                        {
                            pod.SnapPreviousPose();
                        }
                    }
                }
                c.FireCmd = nc.Fire;
                c.BrakeCmd = nc.Brake;
                c.ThrottleCmd = nc.Throttle;
                c.SteerCmd = nc.Steer;
                c.MaxThermalRatio = nc.MaxThermalRatio;
                c.Grid.ApplyReplicatedCoreHpRatio(nc.CoreHpRatio, nc.Alive);
                c.X = nc.Pos.X; c.Y = nc.Pos.Y; c.Z = nc.Pos.Z;
                c.CurrRotX = nc.Rot.X; c.CurrRotY = nc.Rot.Y; c.CurrRotZ = nc.Rot.Z; c.CurrRotW = nc.Rot.W;
                c.VelX = nc.Vel.X; c.VelY = nc.Vel.Y; c.VelZ = nc.Vel.Z;
                c.Speed = MathF.Sqrt(c.VelX * c.VelX + c.VelZ * c.VelZ);
                var forward = Vector3.Transform(Vector3.UnitZ, NormalizeQuat(nc.Rot));
                c.Yaw = MathF.Atan2(forward.X, forward.Z);
                c.AimX = nc.Pos.X + MathF.Sin(nc.AimYaw) * 25f;
                c.AimZ = nc.Pos.Z + MathF.Cos(nc.AimYaw) * 25f;
                c.AimY = nc.Pos.Y + MathF.Tan(nc.AimPitchDeg * (MathF.PI / 180f)) * 25f;
                if (nc.Snap)
                {
                    _contenderTimeline[nc.SlotId].Clear();
                    _contenderWalkerTimelines.Remove(nc.SlotId);
                    _clientTrackHasPrev[nc.SlotId] = false;
                    _clientTrackDistAccum[nc.SlotId] = 0f;
                }
                PushPoseSample(_contenderTimeline[nc.SlotId], pkt.SimTime, nc.Pos, nc.Rot, nc.Vel);
            }
            _connectedHumans = CountHumanContenders();

            // Combat spectators in PVS (must apply BEFORE walkers so spectator poses are current for walker ComPos/ComRot!)
            for (int i = 0; i < pkt.CombatSpectators.Count; i++)
            {
                var cs = pkt.CombatSpectators[i];
                if (cs.Id < _lastCombatSpecSeenSeq.Length)
                {
                    _lastCombatSpecSeenSeq[cs.Id] = pkt.SnapshotSeq;
                }
                ApplySpectatorSnapshot(cs, pkt.SimTime);
            }

            var allSpecs = _viewState.Spectators.Spectators;
            for (int i = 0; i < allSpecs.Count && i < _spectatorVisible.Length; i++)
            {
                if (_spectatorVisible[i] &&
                    allSpecs[i].Stance != SpectatorStance.Neutral &&
                    pkt.SnapshotSeq > _lastCombatSpecSeenSeq[i] + 2)
                {
                    _spectatorVisible[i] = false;
                    _spectatorTimeline[i].Clear();
                    _spectatorWalkerTimelines.Remove(i);
                }
            }

            // Walkers in PVS
            for (int i = 0; i < pkt.Walkers.Count; i++)
            {
                var nw = pkt.Walkers[i];
                if (nw.IsContender && nw.EntityId == _localContenderId)
                {
                    continue;
                }
                var map = nw.IsContender ? _contenderWalkerTimelines : _spectatorWalkerTimelines;
                if (!map.TryGetValue(nw.EntityId, out var list))
                {
                    list = new List<WalkerSample>(16);
                    map[nw.EntityId] = list;
                }
                if (list.Count >= 16) list.RemoveAt(0);
                var snap = nw.Snapshot;
                if (nw.IsContender && nw.EntityId < _viewState.Contenders.Count)
                {
                    var c = _viewState.Contenders[nw.EntityId];
                    var g = WalkerGeometrySpec.GetForChassis(c.Grid.Spec.Id);
                    snap.GeomScale = g.ModelHalfHeight > 1e-4f ? c.Grid.Spec.HalfHeight / g.ModelHalfHeight : 1f;
                    snap.IsDigitigrade = g.IsDigitigrade;
                    snap.IsArachnidUp = g.IsArachnidUp;
                    snap.ComPos = new Vector3(c.X, c.Y, c.Z);
                    snap.ComRot = NormalizeQuat(new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));
                }
                else if (!nw.IsContender && nw.EntityId < allSpecs.Count)
                {
                    var s = allSpecs[nw.EntityId];
                    var g = WalkerGeometrySpec.GetForChassis(s.Grid.Spec.Id);
                    snap.GeomScale = g.ModelHalfHeight > 1e-4f ? s.Grid.Spec.HalfHeight / g.ModelHalfHeight : 1f;
                    snap.IsDigitigrade = g.IsDigitigrade;
                    snap.IsArachnidUp = g.IsArachnidUp;
                    snap.ComPos = new Vector3(s.X, s.Y, s.Z);
                    snap.ComRot = NormalizeQuat(new Quaternion(s.CurrRotX, s.CurrRotY, s.CurrRotZ, s.CurrRotW));
                }
                if (list.Count > 0)
                {
                    var prevSnap = list[^1].Snap;
                    if (prevSnap.LegCount != snap.LegCount ||
                        prevSnap.IsArachnidUp != snap.IsArachnidUp ||
                        prevSnap.IsDigitigrade != snap.IsDigitigrade ||
                        Vector3.DistanceSquared(prevSnap.ComPos, snap.ComPos) > HardSnapThresholdM * HardSnapThresholdM)
                    {
                        list.Clear();
                    }
                }
                list.Add(new WalkerSample { SimTime = pkt.SimTime, Snap = snap });
            }
        }

        private void ApplySpectatorOrbit(DecodedSpectatorOrbitSnapshot orbit)
        {
            // Clear visibility for neutral spectators in this half before re-marking PVS ones
            var specs = _viewState.Spectators.Spectators;
            for (int i = orbit.HalfIndex; i < specs.Count; i += 2)
            {
                if (specs[i].Stance == SpectatorStance.Neutral)
                {
                    _spectatorVisible[i] = false;
                }
            }
            for (int i = 0; i < orbit.Spectators.Count; i++)
            {
                var ns = orbit.Spectators[i];
                if (ns.Stance != SpectatorStance.Neutral && ns.Id < _lastCombatSpecSeenSeq.Length)
                {
                    _lastCombatSpecSeenSeq[ns.Id] = orbit.SnapshotSeq;
                }
                ApplySpectatorSnapshot(ns, _latestServerSimTime);
            }
        }

        private void ApplySpectatorSnapshot(in NetSpectatorState ns, float simTime)
        {
            if (ns.Id >= _spectatorVisible.Length || ns.Id >= _viewState.Spectators.Spectators.Count) return;
            _spectatorVisible[ns.Id] = true;
            var s = _viewState.Spectators.Spectators[ns.Id];
            s.Stance = ns.Stance;
            s.TargetContenderId = ns.TargetContenderId >= 0 ? ns.TargetContenderId : null;
            s.X = ns.Pos.X; s.Y = ns.Pos.Y; s.Z = ns.Pos.Z;
            s.CurrRotX = ns.Rot.X; s.CurrRotY = ns.Rot.Y; s.CurrRotZ = ns.Rot.Z; s.CurrRotW = ns.Rot.W;
            s.VelX = ns.Vel.X; s.VelY = ns.Vel.Y; s.VelZ = ns.Vel.Z;
            if (ns.Snap) _spectatorTimeline[ns.Id].Clear();
            PushPoseSample(_spectatorTimeline[ns.Id], simTime, ns.Pos, ns.Rot, ns.Vel);

            if (_localContenderId >= 0 && _localContenderId < _viewState.Contenders.Count)
            {
                var tl = LocalContender.TargetLock;
                if (tl.LockedStableId != 0 &&
                    tl.HasLiveLos &&
                    tl.Kind == TargetKind.Spectator &&
                    tl.EntityId == s.Id)
                {
                    tl.LastKnownX = s.X;
                    tl.LastKnownY = s.Y;
                    tl.LastKnownZ = s.Z;
                    tl.LastKnownVelX = s.VelX;
                    tl.LastKnownVelY = s.VelY;
                    tl.LastKnownVelZ = s.VelZ;
                    if (s.Grid.MaxCoreHp > 0f)
                    {
                        tl.LastKnownCoreHp = s.Grid.CoreHp;
                        tl.LastKnownMaxCoreHp = s.Grid.MaxCoreHp;
                    }
                }
            }
        }

        private void ApplyRadarContacts(DecodedRadarContactsSnapshot radar)
        {
            var obs = _viewState.GetOrCreateObserverState(_localContenderId);
            obs.ClearContenderContacts();
            for (int i = 0; i < radar.Contenders.Count; i++)
            {
                var rc = radar.Contenders[i];
                var mem = new PlayerContactMemory
                {
                    VisibleToPlayer = rc.Visible,
                    FaintHorizonPing = rc.FaintHorizon,
                    HasEverBeenSeen = rc.HasEverBeenSeen,
                    LastSeenAge = rc.LastSeenAge,
                    LastSeenX = rc.LastSeenX,
                    LastSeenZ = rc.LastSeenZ
                };
                obs.SetContenderContact(rc.EntityId, in mem);
            }

            obs.ClearSpectatorContacts();
            for (int i = 0; i < radar.Spectators.Count; i++)
            {
                var rs = radar.Spectators[i];
                if (rs.EntityId >= _viewState.Spectators.Spectators.Count) continue;
                int sId = _viewState.Spectators.Spectators[rs.EntityId].Id;
                var mem = new PlayerContactMemory
                {
                    VisibleToPlayer = rs.Visible,
                    FaintHorizonPing = rs.FaintHorizon,
                    HasEverBeenSeen = rs.HasEverBeenSeen,
                    LastSeenAge = rs.LastSeenAge,
                    LastSeenX = rs.LastSeenX,
                    LastSeenZ = rs.LastSeenZ
                };
                obs.SetSpectatorContact(sId, in mem);
            }
        }

        private void ApplyEventBatch(SimEventBatchMsg batch)
        {
            for (int i = 0; i < batch.Events.Count; i++)
            {
                switch (batch.Events[i])
                {
                    case ShotFiredEvent shot:
                        _viewState.Tracers.Add(new TracerEvent(
                            shot.StartX, shot.StartY, shot.StartZ,
                            shot.EndX, shot.EndY, shot.EndZ,
                            shot.ColorRgba,
                            shot.Ttl,
                            (WeaponVisualClass)shot.WeaponClass,
                            shot.WeaponId,
                            shot.TracerId));
                        break;
                    case HitImpactEvent hit:
                        _viewState.HitEvents.Add(new HitFeedbackEvent(
                            hit.EventId,
                            hit.HitX, hit.HitY, hit.HitZ,
                            hit.NormalX, hit.NormalY, hit.NormalZ,
                            hit.SourceX, hit.SourceY, hit.SourceZ,
                            (HitTargetKind)hit.TargetKind,
                            hit.TargetId,
                            hit.CellX, hit.CellY,
                            (WeaponVisualClass)hit.WeaponClass,
                            hit.WeaponId,
                            hit.IsAirburst,
                            hit.Ttl));
                        if (hit.TargetKind == (byte)HitTargetKind.Contender && hit.TargetId >= 0 && hit.TargetId < _viewState.Contenders.Count)
                        {
                            _viewState.Contenders[hit.TargetId].Grid.ApplyReplicatedDamage(
                                hit.CellX, hit.CellY, hit.NewCellArmor, hit.NewCellTemp, hit.NewCoreHp, hit.HitSequence);
                        }
                        else if (hit.TargetKind == (byte)HitTargetKind.Spectator)
                        {
                            int sIdx = _viewState.Spectators.ResolveSlotIndex(hit.TargetId);
                            if (sIdx >= 0 && sIdx < _viewState.Spectators.Spectators.Count)
                            {
                                _viewState.Spectators.Spectators[sIdx].Grid.ApplyReplicatedDamage(
                                    hit.CellX, hit.CellY, hit.NewCellArmor, hit.NewCellTemp, hit.NewCoreHp, hit.HitSequence);
                            }
                        }
                        break;
                    case TerrainStampEvent stamp:
                        ApplyTerrainStamp(stamp);
                        break;
                    case BuildingFractureEvent bldgEv:
                        if (_viewState.ApplyBuildingFracture(bldgEv.BuildingId, bldgEv.CollapsedMask, bldgEv.DamagedMask, recordInLedger: true) &&
                            _predWorld is not null)
                        {
                            _hasPendingDirtyPredTiles = true;
                        }
                        break;
                    case WallBreachEvent wallEv:
                        if (_viewState.ApplyWallCellBreach(wallEv, recordInLedger: true) &&
                            _predWorld is not null)
                        {
                            _hasPendingDirtyPredTiles = true;
                        }
                        break;
                    case TreeStateEvent treeEv:
                        if (!treeEv.IsCrackOnly &&
                            _viewState.ApplyTreeState(treeEv.TreeId, (SionTreeState)treeEv.State, recordInLedger: true) &&
                            _predWorld is not null)
                        {
                            _hasPendingDirtyPredTiles = true;
                        }
                        break;
                    case FloodlightStateEvent floodEv:
                        if (_viewState.ApplyFloodlightState(floodEv.TowerId, (FloodlightState)floodEv.State, floodEv.CollapseYaw, recordInLedger: true) &&
                            _predWorld is not null)
                        {
                            _hasPendingDirtyPredTiles = true;
                        }
                        break;
                    case CuratedPropStateEvent propEv:
                        if (!propEv.IsCrackOnly)
                        {
                            _viewState.ApplyCuratedPropState(propEv.PropId, (CuratedPropState)propEv.State, recordInLedger: true);
                        }
                        break;
                    case ArenaRepairEvent:
                        _viewState.RepairArenaScars();
                        if (_predWorld is not null)
                        {
                            _hasPendingDirtyPredTiles = true;
                        }
                        break;
                    case StadiumFootballStateEvent sf:
                        if (_viewState.StadiumFootball.Enabled)
                        {
                            _viewState.StadiumFootball.GoalScoredThisMatch = sf.GoalScoredThisMatch;
                            _viewState.StadiumFootball.LastTouchedByEntityId = sf.LastTouchedByEntityId;
                            var q = new Quaternion(sf.RotX, sf.RotY, sf.RotZ, sf.RotW);
                            q = q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity;
                            _viewState.StadiumFootball.ApplyPose(
                                new Vector3(sf.PosX, sf.PosY, sf.PosZ),
                                q,
                                new Vector3(sf.VelX, sf.VelY, sf.VelZ),
                                snapPrev: sf.SnapPrev);
                        }
                        break;
                    case StadiumGoalEvent sg:
                        if (_viewState.StadiumFootball.Enabled)
                        {
                            _viewState.StadiumFootball.GoalScoredThisMatch = true;
                            _viewState.StadiumFootball.LastScoringGoalSign = sg.GoalSign;
                        }
                        break;
                    case DropSpawnedEvent ds:
                        _viewState.ApplyReplicatedDropSpawned(
                            ds.DropId, ds.X, ds.Z,
                            ds.ChassisId is not null && Catalog.ChassisById.TryGetValue(ds.ChassisId, out var cs) ? cs : null,
                            Catalog.TryGetModule(ds.ModuleId, out var ms) ? ms : null,
                            (FieldRepairKind)ds.RepairKind,
                            ds.IsContested,
                            ds.IsSalvagedWreck,
                            GroundDrop.DequantizeArmorRatio(ds.ArmorRatioByte));
                        break;
                    case DropPickedUpEvent dp:
                        _viewState.ApplyReplicatedDropPickedUp(dp.DropId);
                        break;
                    case ContenderRepairEvent rep:
                        if (rep.ContenderId >= 0 && rep.ContenderId < _viewState.Contenders.Count)
                        {
                            var repaired = _viewState.Contenders[rep.ContenderId];
                            repaired.Grid.ApplyReplicatedRepair(rep.NewCoreHp, rep.ArmorBytes);
                            repaired.ActiveHoTRemainingSec = rep.HoTRemainingSec;
                            var evHoTKind = (FieldRepairKind)rep.HoTKind;
                            repaired.ActiveHoTKind = evHoTKind is FieldRepairKind.SlowPatch or FieldRepairKind.InstantCoreKit && rep.HoTRemainingSec > 0f
                                ? evHoTKind
                                : FieldRepairKind.None;
                            repaired.ActiveHoTPauseSec = repaired.ActiveHoTKind == FieldRepairKind.InstantCoreKit
                                ? MathF.Max(0f, rep.HoTPauseSec)
                                : 0f;
                            repaired.DamageVersion++;
                        }
                        break;
                    case ContenderLoadoutEvent cl:
                        if (cl.ContenderId >= 0 && cl.ContenderId < _viewState.Contenders.Count)
                        {
                            string prevChassisId = _viewState.Contenders[cl.ContenderId].Grid.Spec.Id;
                            ApplyLoadoutToContender(_viewState.Contenders[cl.ContenderId], cl);
                            bool chassisSwapped = !string.Equals(prevChassisId, cl.ChassisId, StringComparison.Ordinal);
                            if (chassisSwapped)
                            {
                                _contenderWalkerTimelines.Remove(cl.ContenderId);
                            }
                            if (FindActivePodForContender(cl.ContenderId) is { } activeContenderPod)
                            {
                                activeContenderPod.Chassis = _viewState.Contenders[cl.ContenderId].Grid.Spec;
                            }
                            if (cl.ContenderId == _localContenderId)
                            {
                                var l = LocalContender;
                                if (chassisSwapped)
                                {
                                    _pendingChassisSwapSnap = true;
                                    _lastCorePvsDriftSnapTimer = 0f;
                                    _lastAckedInput = default;
                                    _predErrorPos = Vector3.Zero;
                                    _predErrorRot = Quaternion.Identity;
                                    if (l.IsGroundedActive)
                                    {
                                        float groundY = _viewState.Terrain.SampleHeight(l.X, l.Z);
                                        if (l.Grid.Spec.IsVtol)
                                        {
                                            l.TargetHoverAltY = groundY + MatchRules.VtolDefaultHoverAgl;
                                            l.Y = l.TargetHoverAltY + MatchRules.GetRideHeight(l.Grid.Spec);
                                        }
                                        else
                                        {
                                            l.TargetHoverAltY = 0f;
                                            l.Y = MathF.Max(l.Y, groundY + MatchRules.GetRideHeight(l.Grid.Spec) + (l.Grid.Spec.IsWalker ? 0.02f : 0.1f));
                                        }
                                    }
                                    else if (!l.Grid.Spec.IsVtol)
                                    {
                                        l.TargetHoverAltY = 0f;
                                    }
                                    l.SnapPreviousPose();
                                }
                                if (FindActivePodForContender(l.Id) is { } lp)
                                {
                                    lp.Chassis = l.Grid.Spec;
                                }
                                SpawnLocalPredictionBody(
                                    new Vector3(l.X, l.Y, l.Z),
                                    NormalizeQuat(new Quaternion(l.CurrRotX, l.CurrRotY, l.CurrRotZ, l.CurrRotW)),
                                    new Vector3(l.VelX, l.VelY, l.VelZ),
                                    Vector3.Zero);
                            }
                        }
                        break;
                    case EntitySlotControlEvent slotCtrl:
                        if (slotCtrl.ContenderId >= 0 && slotCtrl.ContenderId < _viewState.Contenders.Count)
                        {
                            var c = _viewState.Contenders[slotCtrl.ContenderId];
                            c.IsHuman = slotCtrl.IsHuman;
                            c.Name = slotCtrl.Name;
                            _connectedHumans = CountHumanContenders();
                        }
                        break;
                    case BroadcastLineEvent bl:
                        _viewState.Broadcast.Emit(bl.Timestamp, (BroadcastKind)bl.Kind, bl.Text);
                        break;
                    case ContenderEliminatedEvent elim:
                        if (elim.VictimId >= 0 && elim.VictimId < _viewState.Contenders.Count)
                        {
                            var v = _viewState.Contenders[elim.VictimId];
                            v.Lifecycle = (ContenderLifecycle)elim.VictimLifecycleByte;
                            if (v.Lifecycle == ContenderLifecycle.Eliminated)
                            {
                                _viewState.RecordContenderEliminated(v);
                            }
                            v.Grid.ApplyReplicatedDamage(0, 0, 0f, v.Grid.Temperature[0, 0], 0f, v.Grid.HitSequence + 1);
                        }
                        if (!elim.IsSpectatorKiller && elim.KillerId >= 0 && elim.KillerId < _viewState.Contenders.Count)
                        {
                            _viewState.Contenders[elim.KillerId].Kills = elim.KillerKills;
                        }
                        break;
                    case DeathRecapEvent recap:
                        if (recap.VictimContenderId == _localContenderId)
                        {
                            var local = LocalContender;
                            local.LastDeathRecap = recap.ToReport();
                            local.DeathRecapVersion = recap.RecapVersion;
                            local.DamageDealt = recap.DamageDealt;
                            local.ArmorDamageDealt = recap.ArmorDamageDealt;
                            local.CoreDamageDealt = recap.CoreDamageDealt;
                            local.ComponentsDestroyed = recap.ComponentsDestroyed;
                            local.CoreHits = recap.CoreHits;
                            local.CoreBreaches = recap.CoreBreaches;
                            local.Kills = recap.Kills;
                            local.ContenderKills = recap.ContenderKills;
                            local.SpectatorKills = recap.SpectatorKills;
                            if (recap.IsFinalElimination)
                            {
                                _viewState.RecordContenderEliminated(local);
                            }
                        }
                        break;
                    case PlayerCombatStatsEvent stats:
                        if (stats.ContenderId == _localContenderId)
                        {
                            var local = LocalContender;
                            if (stats.StatsVersion >= local.CombatStatsVersion)
                            {
                                local.CombatStatsVersion = stats.StatsVersion;
                                local.DamageDealt = stats.DamageDealt;
                                local.ArmorDamageDealt = stats.ArmorDamageDealt;
                                local.CoreDamageDealt = stats.CoreDamageDealt;
                                local.ComponentsDestroyed = stats.ComponentsDestroyed;
                                local.CoreHits = stats.CoreHits;
                                local.CoreBreaches = stats.CoreBreaches;
                                local.Kills = stats.Kills;
                                local.ContenderKills = stats.ContenderKills;
                                local.SpectatorKills = stats.SpectatorKills;
                            }
                        }
                        break;
                    case DropPodEvent dpe:
                        ApplyReplicatedDropPodEventSmoothed(dpe);
                        break;
                    case OrdnanceNodeEvent:
                        // Forwarded to _pendingClientEvents; ClientOrdnanceMirror attaches in Cut 7b
                        break;
                    case SpectatorDestroyedEvent sdet:
                    {
                        int sIdx = _viewState.Spectators.ResolveSlotIndex(sdet.SpectatorId);
                        if (sIdx >= 0 && sIdx < _viewState.Spectators.Spectators.Count)
                        {
                            var s = _viewState.Spectators.Spectators[sIdx];
                            s.Grid.ApplyReplicatedDamage(0, 0, 0f, s.Grid.Temperature[0, 0], 0f, s.Grid.HitSequence + 1);
                        }
                        if (sdet.KillerContenderId >= 0 && sdet.KillerContenderId < _viewState.Contenders.Count)
                        {
                            _viewState.Contenders[sdet.KillerContenderId].Kills = sdet.KillerKills;
                        }
                        break;
                    }
                    case SpectatorReinforcedEvent sre:
                    {
                        int sIdx = (uint)sre.SlotIndex < (uint)_viewState.Spectators.Spectators.Count
                            ? sre.SlotIndex
                            : _viewState.Spectators.ResolveSlotIndex(sre.SpectatorId);
                        if (sIdx >= 0 && sIdx < _viewState.Spectators.Spectators.Count)
                        {
                            var mounted = new List<(string, string, byte)>(Math.Max(sre.Mounted.Count, sre.ModuleIds.Length));
                            if (sre.Mounted.Count > 0)
                            {
                                for (int m = 0; m < sre.Mounted.Count; m++)
                                {
                                    mounted.Add((sre.Mounted[m].ModuleId, sre.Mounted[m].HardpointId, sre.Mounted[m].FireGroupMask));
                                }
                            }
                            else if (sre.ModuleIds.Length > 0 && Catalog.TryGetChassisSpecOrExemplar(sre.ChassisId, out var fallbackSpec))
                            {
                                var usedHp = new HashSet<string>(StringComparer.Ordinal);
                                for (int m = 0; m < sre.ModuleIds.Length; m++)
                                {
                                    string modId = sre.ModuleIds[m];
                                    if (!Catalog.TryGetModule(modId, out var modSpec)) continue;
                                    for (int h = 0; h < fallbackSpec.Hardpoints.Length; h++)
                                    {
                                        var hp = fallbackSpec.Hardpoints[h];
                                        if (ChassisGrid.CanFit(hp, modSpec) && usedHp.Add(hp.Id))
                                        {
                                            mounted.Add((modId, hp.Id, 1));
                                            break;
                                        }
                                    }
                                }
                            }
                            ReplaceReplicatedSpectatorSlot(
                                sIdx,
                                sre.SpectatorId,
                                (SpectatorTier)sre.Tier,
                                sre.Stance,
                                sre.TargetContenderId,
                                sre.ChassisId,
                                coreHp: -1f,
                                maxCoreHp: -1f,
                                ReadOnlySpan<byte>.Empty,
                                mounted,
                                sre.X,
                                sre.Y,
                                sre.Z,
                                sre.Yaw,
                                sre.VelX,
                                sre.VelY,
                                sre.VelZ,
                                sre.InPvs,
                                pushSpawnSample: true);
                        }
                        break;
                    }
                    case MatchResetEvent reset:
                        if (!TryValidateInitialMatchStateMapHash(reset.FullInitialState, out string? resetMismatchReason))
                        {
                            _joined = false;
                            _lastError = resetMismatchReason;
                            DisconnectGracefully(resetMismatchReason ?? "Sion map asset hash mismatch");
                            return;
                        }
                        _loadedMatchGeneration = 0;
                        _awaitingLoadBarrier = false;
                        ApplyInitialMatchState(reset.FullInitialState, reset.AssignedContenderId);
                        if (_viewState.Phase == MatchPhase.Active)
                        {
                            _awaitingLoadBarrier = true;
                            if (!DeferMapLoadedAck)
                            {
                                NotifyClientMapLoaded();
                            }
                        }
                        else if (_joined && IsConnectionLive)
                        {
                            long postResetUtcMs = CurrentClockUtcMs();
                            SendSchemaMessage(new ClientKeepaliveMsg
                            {
                                ClientSendMs = unchecked((uint)postResetUtcMs),
                                LoadedMatchGeneration = _loadedMatchGeneration
                            });
                        }
                        break;
                    case MatchStartedEvent started:
                        if (started.MatchGeneration == _matchGeneration || started.MatchGeneration == 0)
                        {
                            bool wasLobby = _viewState.Phase == MatchPhase.Lobby;
                            _viewState.Phase = MatchPhase.Active;
                            _lobbyState = null;
                            _awaitingLoadBarrier = true;
                            if (wasLobby && _predWorld is not null)
                            {
                                var local = LocalContender;
                                SyncPredictionTileWindows(local.X, local.Z, rebuildDirtyResident: false);
                            }
                            if (!DeferMapLoadedAck)
                            {
                                NotifyClientMapLoaded();
                            }
                        }
                        break;
                    case LockedTargetTelemetryEvent tel:
                        ApplyLockedTargetTelemetry(LocalContender, tel, batch.SimTick);
                        break;
                    case WeatherUpdatedEvent wEv:
                        if (wEv.Weather is not null)
                        {
                            _viewState.SetWeather(wEv.Weather);
                        }
                        break;
                    case DroneDestroyedEvent dde:
                        if (dde.DroneId < CameraDroneSwarm.MaxCapacity)
                        {
                            ref var slot = ref _remoteDrones[dde.DroneId];
                            slot.Lifecycle = CameraDroneLifecycle.DestroyedPause;
                            slot.SpotlightOn = false;
                            slot.LocallySuppressedByDestroy = true;
                            slot.DestroySuppressedSeq = Math.Max(dde.ServerDroneSeq, _lastDroneSwarmSeq);
                            slot.VisualErrPos = Vector3.Zero;
                        }
                        break;
                }
                _pendingClientEvents.Add(batch.Events[i]);
            }
            if (_pendingClientEvents.Count > 4096)
            {
                _pendingClientEvents.RemoveRange(0, _pendingClientEvents.Count - 4096);
            }
        }

        private void ApplyDroneSwarmState(DecodedDroneSwarmSnapshot pkt)
        {
            _viewState.Spectators.SetReplicatedClearanceAggroByte(_localContenderId, pkt.LocalClearanceAggroByte);
            if (pkt.TotalActiveCount > 0)
            {
                _remoteDroneCount = Math.Min((int)pkt.TotalActiveCount, CameraDroneSwarm.MaxCapacity);
            }

            float nowT = MathF.Max(_droneClockSec, _latestServerSimTime);
            _droneClockSec = nowT;

            for (int i = 0; i < pkt.Drones.Count; i++)
            {
                var r = pkt.Drones[i];
                if (r.DroneId >= CameraDroneSwarm.MaxCapacity) continue;

                ref var slot = ref _remoteDrones[r.DroneId];
                if (slot.LocallySuppressedByDestroy)
                {
                    if (pkt.SnapshotSeq <= slot.DestroySuppressedSeq ||
                        r.Lifecycle == CameraDroneLifecycle.DestroyedPause)
                    {
                        continue;
                    }
                    slot.LocallySuppressedByDestroy = false;
                }

                bool hardSnap = !slot.Valid ||
                    r.Lifecycle == CameraDroneLifecycle.Reentry ||
                    slot.Lifecycle == CameraDroneLifecycle.DestroyedPause ||
                    r.Lifecycle == CameraDroneLifecycle.DestroyedPause;

                if (!hardSnap)
                {
                    Vector3 curPos = ComputeRemoteDronePos(in slot, nowT);
                    Vector3 err = curPos - r.Pos;
                    slot.VisualErrPos = err.LengthSquared() <= 36f ? err : Vector3.Zero;
                }
                else
                {
                    slot.VisualErrPos = Vector3.Zero;
                }

                slot.Valid = true;
                slot.AuthPos = r.Pos;
                slot.AuthVel = r.Vel;
                slot.AuthYaw = r.Yaw;
                slot.AuthPitch = r.Pitch;
                slot.AuthTime = nowT;
                slot.Lifecycle = r.Lifecycle;
                slot.Intensity = r.Intensity;
                slot.HealthQuarter = r.HealthQuarter;
                slot.SpotlightOn = r.SpotlightOn;
            }
        }

        private void ApplyEntitySync(EntitySyncSnapshotMsg sync)
        {
            if (sync.IsContender && sync.EntityId >= 0 && sync.EntityId < _viewState.Contenders.Count)
            {
                var c = _viewState.Contenders[sync.EntityId];
                string prevChassisId = c.Grid.Spec.Id;
                c.X = sync.PosX; c.Y = sync.PosY; c.Z = sync.PosZ; c.Yaw = sync.Yaw;
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, sync.Yaw);
                c.CurrRotX = q.X; c.CurrRotY = q.Y; c.CurrRotZ = q.Z; c.CurrRotW = q.W;
                c.SnapPreviousPose();
                if (sync.ContenderLoadout is not null)
                {
                    ApplyLoadoutToContender(c, sync.ContenderLoadout);
                }
                c.Grid.ApplyReplicatedArmorBytes(sync.ArmorBytes);
                c.Grid.ApplyReplicatedDamage(0, 0, c.Grid.Armor[0, 0], c.Grid.Temperature[0, 0], sync.Alive ? sync.CoreHp : 0f, c.Grid.HitSequence);
                if (sync.EntityId == _localContenderId)
                {
                    if (!string.Equals(prevChassisId, c.Grid.Spec.Id, StringComparison.Ordinal))
                    {
                        _pendingChassisSwapSnap = true;
                        _lastCorePvsDriftSnapTimer = 0f;
                        _lastAckedInput = default;
                        _predErrorPos = Vector3.Zero;
                        _predErrorRot = Quaternion.Identity;
                    }
                    c.TargetHoverAltY = c.Grid.Spec.IsVtol ? (c.Y - c.Grid.Spec.HalfHeight) : 0f;
                    if (FindActivePodForContender(c.Id) is { } lp)
                    {
                        lp.Chassis = c.Grid.Spec;
                    }
                    SpawnLocalPredictionBody(
                        new Vector3(c.X, c.Y, c.Z),
                        q,
                        new Vector3(c.VelX, c.VelY, c.VelZ),
                        Vector3.Zero);
                }
                _contenderTimeline[c.Id].Clear();
                _contenderWalkerTimelines.Remove(c.Id);
                PushPoseSample(_contenderTimeline[c.Id], _latestServerSimTime, new Vector3(c.X, c.Y, c.Z), q, Vector3.Zero);
            }
            else if (!sync.IsContender)
            {
                int sIdx = _viewState.Spectators.ResolveSlotIndex(sync.EntityId);
                if (sIdx >= 0 && sIdx < _viewState.Spectators.Spectators.Count)
                {
                    var s = _viewState.Spectators.Spectators[sIdx];
                    s.X = sync.PosX; s.Y = sync.PosY; s.Z = sync.PosZ; s.Yaw = sync.Yaw;
                    s.TargetHoverAltY = s.Grid.Spec.IsVtol ? (s.Y - s.Grid.Spec.HalfHeight) : 0f;
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, sync.Yaw);
                    s.CurrRotX = q.X; s.CurrRotY = q.Y; s.CurrRotZ = q.Z; s.CurrRotW = q.W;
                    s.SnapPreviousPose();
                    s.Grid.ApplyReplicatedArmorBytes(sync.ArmorBytes);
                    s.Grid.ApplyReplicatedDamage(0, 0, s.Grid.Armor[0, 0], s.Grid.Temperature[0, 0], sync.Alive ? sync.CoreHp : 0f, s.Grid.HitSequence);
                    _spectatorTimeline[sIdx].Clear();
                    _spectatorWalkerTimelines.Remove(sIdx);
                    PushPoseSample(_spectatorTimeline[sIdx], _latestServerSimTime, new Vector3(s.X, s.Y, s.Z), q, Vector3.Zero);
                }
            }
        }

        private void ReplaceReplicatedSpectatorSlot(
            int slotIndex,
            int spectatorId,
            SpectatorTier tier,
            byte stanceByte,
            int targetContenderId,
            string chassisId,
            float coreHp,
            float maxCoreHp,
            ReadOnlySpan<byte> armorBytes,
            IReadOnlyList<(string ModuleId, string HardpointId, byte FireGroupMask)> mounted,
            float x,
            float y,
            float z,
            float yaw,
            float velX,
            float velY,
            float velZ,
            bool inPvs,
            bool pushSpawnSample)
        {
            var prev = _viewState.Spectators.Spectators[slotIndex];
            if (!Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec))
            {
                spec = prev.Grid.Spec;
            }
            var grid = new ChassisGrid(spec);
            float resolvedMaxCore = maxCoreHp > 0f ? maxCoreHp : grid.MaxCoreHp;
            float resolvedCore = coreHp >= 0f ? coreHp : resolvedMaxCore;
            if (armorBytes.IsEmpty)
            {
                int cellCount = spec.Width * spec.Height;
                Span<byte> fullArmor = cellCount <= 256 ? stackalloc byte[cellCount] : new byte[cellCount];
                fullArmor.Fill(byte.MaxValue);
                grid.ApplyReplicatedLoadout(
                    spec,
                    resolvedCore,
                    resolvedMaxCore,
                    fullArmor,
                    mounted,
                    null,
                    id => Catalog.TryGetModule(id, out var ms) ? ms : null);
            }
            else
            {
                grid.ApplyReplicatedLoadout(
                    spec,
                    resolvedCore,
                    resolvedMaxCore,
                    armorBytes,
                    mounted,
                    null,
                    id => Catalog.TryGetModule(id, out var ms) ? ms : null);
            }

            var (radarSig, aimSpread, maxSpeed, prefRange) = SpectatorLoadouts.GetTierDefaults(tier, grid.Spec);
            var fresh = new SpectatorState(
                spectatorId,
                tier,
                grid,
                prev.RingAngle,
                prev.RingOffset,
                radarSig,
                aimSpread,
                maxSpeed,
                prefRange)
            {
                Stance = (SpectatorStance)stanceByte,
                TargetContenderId = targetContenderId >= 0 ? targetContenderId : null,
                X = x,
                Y = y,
                Z = z,
                Yaw = yaw,
                VelX = velX,
                VelY = velY,
                VelZ = velZ,
                TargetHoverAltY = grid.Spec.IsVtol ? (y - grid.Spec.HalfHeight) : 0f
            };
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            fresh.CurrRotX = q.X;
            fresh.CurrRotY = q.Y;
            fresh.CurrRotZ = q.Z;
            fresh.CurrRotW = q.W;
            fresh.SnapPreviousPose();

            _viewState.Spectators.ApplyReplicatedSlotReplacement(slotIndex, fresh);
            _spectatorTimeline[slotIndex].Clear();
            _spectatorWalkerTimelines.Remove(slotIndex);
            _spectatorVisible[slotIndex] = inPvs;
            if (inPvs && pushSpawnSample)
            {
                PushPoseSample(
                    _spectatorTimeline[slotIndex],
                    _latestServerSimTime,
                    new Vector3(x, y, z),
                    q,
                    new Vector3(velX, velY, velZ));
            }
        }

        private void ReclaimPredWorldTombstones(int minFreeSlots = 64)
        {
            if (_predWorld is null || _predWorld.FreeBodySlots >= minFreeSlots)
            {
                return;
            }
            if (!_predBody.HasValue)
            {
                _predWorld.Step(1e-5f, 1);
                return;
            }
            var body = _predBody.Value;
            var view = _predWorld.View;
            int lane = body.Lane;
            var savedPos = (view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            var savedRot = (view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var savedLin = (view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
            var savedAng = (view.AngularVelocityX[lane], view.AngularVelocityY[lane], view.AngularVelocityZ[lane]);
            _predWorld.Step(1e-5f, 1);
            _predWorld.SetBodyMotion(body, savedPos, savedRot, savedLin, savedAng);
        }

        private void ApplyTerrainStamp(TerrainStampEvent stamp)
        {
            _viewState.ApplyTerrainStamp(stamp, recordInLedger: true);
            if (_predWorld is not null && _viewState.Terrain.IsHeightmapMode)
            {
                _hasPendingDirtyPredTiles = true;
            }
        }

        private void EnsureStarterBuggyFallbackForRespawn(ContenderState c, float? coreHp = null)
        {
            if (!c.Grid.IsDestroyed) return;
            c.Grid = Catalog.CreateStarterBuggy();
            if (coreHp.HasValue && coreHp.Value > 0f)
            {
                c.Grid.ApplyReplicatedCoreHp(coreHp.Value);
            }
            c.LoadoutVersion++;
            c.DamageVersion++;
            _contenderWalkerTimelines.Remove(c.Id);
        }

        internal static void ApplyLoadoutToContender(ContenderState c, ContenderLoadoutEvent cl)
        {
            if (!Catalog.ChassisById.TryGetValue(cl.ChassisId, out var spec)) return;
            var mounted = new List<(string, string, byte)>(cl.Mounted.Count);
            for (int i = 0; i < cl.Mounted.Count; i++)
            {
                mounted.Add((cl.Mounted[i].ModuleId, cl.Mounted[i].HardpointId, cl.Mounted[i].FireGroupMask));
            }
            c.LoadoutVersion = cl.LoadoutVersion;
            c.ChainFireGroupMask = WeaponGroupRules.SanitizeGroupMask(cl.ChainFireGroupMask);
            c.Cosmetics = CosmeticCatalog.UnpackWire(cl.PackedCosmetics);
            c.Grid.ApplyReplicatedLoadout(
                spec,
                cl.CoreHp,
                cl.MaxCoreHp,
                cl.ArmorBytes,
                mounted,
                cl.CargoIds,
                id => Catalog.TryGetModule(id, out var ms) ? ms : null);
        }

        private void StepProjectedLocalPod(OrbitalPod localPod, float stepDt)
        {
            bool touched = OrbitalDropKinematics.StepPod(
                localPod,
                stepDt,
                _viewState.Terrain,
                QueryLocalDropSurface,
                _viewState.FindClearDropPoint,
                out _,
                out _);
            if (touched)
            {
                localPod.Phase = OrbitalPodPhase.RetroBurn;
                localPod.LastAgl = 0f;
                localPod.VelY = -OrbitalPodPreset.GetContender(_viewState.MapKind).TargetTouchdownSpeed;
            }
        }

        internal void ApplyReplicatedDropPodEventSmoothed(DropPodEvent dpe)
        {
            var kind = (DropPodEventKind)dpe.Kind;
            var podKind = (OrbitalPodKind)dpe.PodKind;
            if (kind == DropPodEventKind.PodTouchdownBlowPetals || kind == DropPodEventKind.PodCancelled)
            {
                _viewState.OrbitalDrop.ApplyReplicatedDropPodEvent(dpe, QueryLocalDropSurface);
                _podErrPos.Remove(dpe.PodId);
                _podErrRot.Remove(dpe.PodId);
                return;
            }

            // Single pose authority for contender pods: CorePvs + local prediction own pose;
            // never let delayed Schema PodLaunched / PodRetroBurnStart events rewind an active contender pod's X/Y/Z/Vel.
            if (podKind == OrbitalPodKind.Contender &&
                (kind == DropPodEventKind.PodLaunched || kind == DropPodEventKind.PodRetroBurnStart))
            {
                OrbitalPod? existingContenderPod = (dpe.ContenderId >= 0 ? FindActivePodForContender(dpe.ContenderId) : null)
                    ?? FindActivePodById(dpe.PodId);
                if (existingContenderPod is not null && existingContenderPod.PodKind == OrbitalPodKind.Contender)
                {
                    int prevPodId = existingContenderPod.PodId;
                    bool adoptingSynthetic = prevPodId < 0;
                    bool waveChanged = existingContenderPod.WaveIndex != dpe.WaveIndex;
                    existingContenderPod.PodId = dpe.PodId;
                    existingContenderPod.WaveIndex = dpe.WaveIndex;
                    existingContenderPod.MapKind = _viewState.MapKind;
                    if (dpe.ChassisId is not null && Catalog.ChassisById.TryGetValue(dpe.ChassisId, out var csAdopted))
                    {
                        existingContenderPod.Chassis = csAdopted;
                    }
                    if (dpe.ContenderId >= 0 && dpe.ContenderId < _viewState.Contenders.Count)
                    {
                        var c = _viewState.Contenders[dpe.ContenderId];
                        c.ActivePodId = dpe.PodId;
                        existingContenderPod.AllowFlatRoofLanding = c.IsHuman && _viewState.MapKind == ArenaMapKind.Sion;
                    }
                    if (kind == DropPodEventKind.PodRetroBurnStart)
                    {
                        existingContenderPod.Phase = OrbitalPodPhase.RetroBurn;
                    }
                    if (adoptingSynthetic || waveChanged)
                    {
                        _podErrPos.Remove(prevPodId);
                        _podErrRot.Remove(prevPodId);
                        _podErrPos.Remove(dpe.PodId);
                        _podErrRot.Remove(dpe.PodId);
                        if (waveChanged && kind == DropPodEventKind.PodLaunched)
                        {
                            existingContenderPod.SnapPreviousPose();
                        }
                        if (dpe.ContenderId == _localContenderId)
                        {
                            _predErrorPos = Vector3.Zero;
                            _predErrorRot = Quaternion.Identity;
                        }
                    }
                    return;
                }

                // Fresh contender pod launched via Schema before CorePvs (e.g. Wave 1/2 respawn):
                // snap contender pose & clear stale error/timeline so pod never interpolates from old death location.
                if (kind == DropPodEventKind.PodLaunched &&
                    dpe.ContenderId >= 0 &&
                    dpe.ContenderId < _viewState.Contenders.Count)
                {
                    var c = _viewState.Contenders[dpe.ContenderId];
                    if (c.Grid.IsDestroyed)
                    {
                        EnsureStarterBuggyFallbackForRespawn(c);
                    }
                    _viewState.OrbitalDrop.ApplyReplicatedDropPodEvent(dpe, QueryLocalDropSurface);
                    c.X = dpe.X;
                    c.Y = dpe.Y + c.Grid.Spec.HalfHeight;
                    c.Z = dpe.Z;
                    c.VelX = dpe.VelX;
                    c.VelY = dpe.VelY;
                    c.VelZ = dpe.VelZ;
                    if (FindActivePodById(dpe.PodId) is { } launchedPod)
                    {
                        c.Yaw = launchedPod.Yaw;
                        c.CurrRotX = launchedPod.CurrRotX;
                        c.CurrRotY = launchedPod.CurrRotY;
                        c.CurrRotZ = launchedPod.CurrRotZ;
                        c.CurrRotW = launchedPod.CurrRotW;
                    }
                    c.SnapPreviousPose();
                    if (dpe.ContenderId == _localContenderId)
                    {
                        _predErrorPos = Vector3.Zero;
                        _predErrorRot = Quaternion.Identity;
                    }
                    else
                    {
                        _contenderTimeline[dpe.ContenderId].Clear();
                        _contenderWalkerTimelines.Remove(dpe.ContenderId);
                    }
                    return;
                }
            }

            if (podKind != OrbitalPodKind.Contender &&
                (kind == DropPodEventKind.PodLaunched || kind == DropPodEventKind.PodRetroBurnStart))
            {
                OrbitalPod? existing = FindActivePodById(dpe.PodId);
                if (existing is not null)
                {
                    Vector3 oldStepDeltaPos = new(existing.X - existing.PrevX, existing.Y - existing.PrevY, existing.Z - existing.PrevZ);
                    Quaternion oldPrevQ = NormalizeQuat(new Quaternion(existing.PrevRotX, existing.PrevRotY, existing.PrevRotZ, existing.PrevRotW));
                    Quaternion oldCurrQ = NormalizeQuat(new Quaternion(existing.CurrRotX, existing.CurrRotY, existing.CurrRotZ, existing.CurrRotW));
                    if (Quaternion.Dot(oldPrevQ, oldCurrQ) < 0f) oldPrevQ = -oldPrevQ;
                    Quaternion oldInvStepLocalRot = NormalizeQuat(Quaternion.Inverse(oldCurrQ) * oldPrevQ);

                    Vector3 oldErrPos = _podErrPos.GetValueOrDefault(dpe.PodId);
                    Quaternion oldErrRot = _podErrRot.TryGetValue(dpe.PodId, out var qr) ? qr : Quaternion.Identity;
                    Vector3 prevVisPos = new Vector3(existing.X, existing.Y, existing.Z) + oldErrPos;
                    Quaternion prevVisRot = NormalizeQuat(oldErrRot * oldCurrQ);

                    _viewState.OrbitalDrop.ApplyReplicatedDropPodEvent(dpe, QueryLocalDropSurface);

                    Vector3 newPos = new(existing.X, existing.Y, existing.Z);
                    Quaternion newRot = NormalizeQuat(new Quaternion(existing.CurrRotX, existing.CurrRotY, existing.CurrRotZ, existing.CurrRotW));
                    Vector3 deltaPos = prevVisPos - newPos;
                    Quaternion deltaRot = NormalizeQuat(prevVisRot * Quaternion.Inverse(newRot));
                    if (deltaRot.W < 0f) deltaRot = -deltaRot;

                    if (deltaPos.Length() <= HardSnapThresholdM)
                    {
                        _podErrPos[dpe.PodId] = deltaPos;
                        _podErrRot[dpe.PodId] = deltaRot;
                        existing.PrevX = existing.X - oldStepDeltaPos.X;
                        existing.PrevY = existing.Y - oldStepDeltaPos.Y;
                        existing.PrevZ = existing.Z - oldStepDeltaPos.Z;
                        Quaternion shiftedPrevRot = NormalizeQuat(newRot * oldInvStepLocalRot);
                        existing.PrevRotX = shiftedPrevRot.X;
                        existing.PrevRotY = shiftedPrevRot.Y;
                        existing.PrevRotZ = shiftedPrevRot.Z;
                        existing.PrevRotW = shiftedPrevRot.W;
                    }
                    else
                    {
                        _podErrPos.Remove(dpe.PodId);
                        _podErrRot.Remove(dpe.PodId);
                        existing.SnapPreviousPose();
                    }
                    return;
                }
            }

            _viewState.OrbitalDrop.ApplyReplicatedDropPodEvent(dpe, QueryLocalDropSurface);
        }

        private OrbitalPod? FindActivePodById(int podId)
        {
            var pods = _viewState.OrbitalDrop.ActivePods;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodId == podId)
                {
                    return pods[i];
                }
            }
            return null;
        }

        private void DecayNonContenderPodErrors(float decay)
        {
            _podErrKeysScratch.Clear();
            foreach (var key in _podErrPos.Keys) _podErrKeysScratch.Add(key);
            for (int i = 0; i < _podErrKeysScratch.Count; i++)
            {
                int id = _podErrKeysScratch[i];
                if (FindActivePodById(id) is null)
                {
                    _podErrPos.Remove(id);
                    _podErrRot.Remove(id);
                    continue;
                }
                Vector3 ep = _podErrPos[id] * decay;
                if (ep.LengthSquared() < 1e-8f)
                {
                    _podErrPos.Remove(id);
                }
                else
                {
                    _podErrPos[id] = ep;
                }
            }

            _podErrKeysScratch.Clear();
            foreach (var key in _podErrRot.Keys) _podErrKeysScratch.Add(key);
            for (int i = 0; i < _podErrKeysScratch.Count; i++)
            {
                int id = _podErrKeysScratch[i];
                if (FindActivePodById(id) is null)
                {
                    _podErrRot.Remove(id);
                    continue;
                }
                Quaternion er = Quaternion.Slerp(_podErrRot[id], Quaternion.Identity, 1f - decay);
                if (MathF.Abs(er.W) > 0.999999f)
                {
                    _podErrRot.Remove(id);
                }
                else
                {
                    _podErrRot[id] = er;
                }
            }
        }

        private static void PushPoseSample(List<PoseSample> timeline, float simTime, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            if (timeline.Count > 0 && simTime <= timeline[timeline.Count - 1].SimTime + 1e-5f)
            {
                return;
            }
            if (timeline.Count >= 24) timeline.RemoveAt(0);
            timeline.Add(new PoseSample { SimTime = simTime, Pos = pos, Rot = NormalizeQuat(rot), Vel = vel });
        }

        private (Vector3 Pos, Quaternion Rot, Vector3 Vel) SamplePoseTimeline(List<PoseSample> timeline, ContenderState fallback)
        {
            if (timeline.Count == 0)
            {
                return (
                    new Vector3(fallback.X, fallback.Y, fallback.Z),
                    NormalizeQuat(new Quaternion(fallback.CurrRotX, fallback.CurrRotY, fallback.CurrRotZ, fallback.CurrRotW)),
                    new Vector3(fallback.VelX, fallback.VelY, fallback.VelZ));
            }
            return SampleTimelineSamples(timeline);
        }

        private (Vector3 Pos, Quaternion Rot, Vector3 Vel) SampleTimelineSamples(List<PoseSample> timeline)
        {
            if (timeline.Count == 1 || _renderTime <= timeline[0].SimTime)
            {
                var p = timeline[0];
                return (p.Pos, p.Rot, p.Vel);
            }
            int last = timeline.Count - 1;
            if (_renderTime >= timeline[last].SimTime)
            {
                var p = timeline[last];
                float extrap = Math.Clamp(_renderTime - p.SimTime, 0f, MaxTailExtrapolationSec);
                return (p.Pos + p.Vel * extrap, p.Rot, p.Vel);
            }
            for (int i = 0; i < last; i++)
            {
                var a = timeline[i];
                var b = timeline[i + 1];
                if (_renderTime >= a.SimTime && _renderTime <= b.SimTime)
                {
                    float dt = b.SimTime - a.SimTime;
                    float span = MathF.Max(1e-5f, dt);
                    float u = Math.Clamp((_renderTime - a.SimTime) / span, 0f, 1f);
                    Quaternion qa = a.Rot;
                    Quaternion qb = b.Rot;
                    if (Quaternion.Dot(qa, qb) < 0f) qb = -qb;
                    Quaternion q = Quaternion.Slerp(qa, qb, u);

                    if (dt > 1e-4f && dt < 0.25f)
                    {
                        // Fritsch-Carlson / PCHIP monotone tangent limiting prevents overshoot/underground dip on sudden stops
                        Vector3 m0 = ClampHermiteTangent(a.Vel, b.Vel, (b.Pos - a.Pos) / dt, out Vector3 m1);
                        float u2 = u * u;
                        float u3 = u2 * u;
                        float h00 = 2f * u3 - 3f * u2 + 1f;
                        float h10 = u3 - 2f * u2 + u;
                        float h01 = -2f * u3 + 3f * u2;
                        float h11 = u3 - u2;
                        Vector3 pos = h00 * a.Pos + h10 * (m0 * dt) + h01 * b.Pos + h11 * (m1 * dt);

                        float dh00 = 6f * u2 - 6f * u;
                        float dh10 = 3f * u2 - 4f * u + 1f;
                        float dh01 = -6f * u2 + 6f * u;
                        float dh11 = 3f * u2 - 2f * u;
                        Vector3 vel = (dh00 * a.Pos + dh10 * (m0 * dt) + dh01 * b.Pos + dh11 * (m1 * dt)) / dt;
                        return (pos, q, vel);
                    }

                    return (
                        Vector3.Lerp(a.Pos, b.Pos, u),
                        q,
                        Vector3.Lerp(a.Vel, b.Vel, u));
                }
            }
            var tail = timeline[last];
            return (tail.Pos, tail.Rot, tail.Vel);
        }

        private static Vector3 ClampHermiteTangent(Vector3 v0, Vector3 v1, Vector3 secant, out Vector3 m1)
        {
            float m0x = ClampPchipAxis(v0.X, v1.X, secant.X, out float m1x);
            float m0y = ClampPchipAxis(v0.Y, v1.Y, secant.Y, out float m1y);
            float m0z = ClampPchipAxis(v0.Z, v1.Z, secant.Z, out float m1z);
            m1 = new Vector3(m1x, m1y, m1z);
            return new Vector3(m0x, m0y, m0z);
        }

        private static float ClampPchipAxis(float d0, float d1, float sec, out float outD1)
        {
            if (MathF.Abs(sec) < 1e-4f)
            {
                outD1 = 0f;
                return 0f;
            }
            float m0 = (d0 * sec <= 0f) ? 0f : d0;
            float m1 = (d1 * sec <= 0f) ? 0f : d1;
            float alpha = m0 / sec;
            float beta = m1 / sec;
            float magSq = alpha * alpha + beta * beta;
            if (magSq > 9f)
            {
                float scale = 3f / MathF.Sqrt(magSq);
                m0 = scale * alpha * sec;
                m1 = scale * beta * sec;
            }
            outD1 = m1;
            return m0;
        }

        private static bool RayIntersectsObb(
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            Vector3 boxPos,
            Quaternion boxRot,
            Vector3 halfExtents,
            out float frac,
            out Vector3 worldNormal)
        {
            Quaternion inv = Quaternion.Conjugate(NormalizeQuat(boxRot));
            Vector3 lo = Vector3.Transform(origin - boxPos, inv);
            Vector3 ld = Vector3.Transform(dir, inv);

            float tMin = 0f;
            float tMax = maxDist;
            Vector3 localNormal = Vector3.UnitY;

            if (!Slab(lo.X, ld.X, -halfExtents.X, halfExtents.X, new Vector3(1, 0, 0), ref tMin, ref tMax, ref localNormal)) { frac = 1f; worldNormal = Vector3.UnitY; return false; }
            if (!Slab(lo.Y, ld.Y, -halfExtents.Y, halfExtents.Y, new Vector3(0, 1, 0), ref tMin, ref tMax, ref localNormal)) { frac = 1f; worldNormal = Vector3.UnitY; return false; }
            if (!Slab(lo.Z, ld.Z, -halfExtents.Z, halfExtents.Z, new Vector3(0, 0, 1), ref tMin, ref tMax, ref localNormal)) { frac = 1f; worldNormal = Vector3.UnitY; return false; }

            if (tMax < tMin || tMin < 0f || tMin > maxDist)
            {
                frac = 1f;
                worldNormal = Vector3.UnitY;
                return false;
            }

            frac = tMin / maxDist;
            worldNormal = Vector3.Normalize(Vector3.Transform(localNormal, boxRot));
            return true;
        }

        private static bool Slab(float o, float d, float minB, float maxB, Vector3 axis, ref float tMin, ref float tMax, ref Vector3 hitNormal)
        {
            if (MathF.Abs(d) < 1e-6f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            Vector3 n = -MathF.Sign(d) * axis;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
            }
            if (t1 > tMin)
            {
                tMin = t1;
                hitNormal = n;
            }
            tMax = MathF.Min(tMax, t2);
            return tMax >= tMin;
        }

        private void SendSchemaMessage(ISchemaWireMessage msg)
        {
            if (_schemaStream is null || _schemaStream.IsClosed) return;
            byte[] payload = SnapshotCodec.SerializeSchemaMessage(msg);
            try
            {
                _schemaStream.SendFramed(payload);
            }
            catch
            {
            }
        }

        private int CountHumanContenders()
        {
            int humans = 0;
            for (int i = 0; i < _viewState.Contenders.Count; i++)
            {
                if (_viewState.Contenders[i].IsHuman) humans++;
            }
            return Math.Max(1, humans);
        }

        private float AdvanceCorePvsDriftSnapTimer(
            ContenderState local,
            DecodedCorePvsSnapshot pkt,
            float baseTimer,
            int unpredictedServerTicks)
        {
            if (!local.IsGroundedActive ||
                local.Grid.Spec.Mobility != MobilityKind.Wheeled ||
                pkt.LocalIsScrambling ||
                pkt.LocalDriveGearState == 3)
            {
                return 0f;
            }
            if (unpredictedServerTicks <= 0)
            {
                return baseTimer;
            }
            if (_lastAckedInput.Brake)
            {
                Quaternion qSnap = NormalizeQuat(pkt.LocalRot);
                Vector3 fwdSnap = Vector3.Transform(Vector3.UnitZ, qSnap);
                Vector3 horizFwd = new(fwdSnap.X, 0f, fwdSnap.Z);
                Vector3 effFwd = horizFwd.LengthSquared() > 1e-4f ? Vector3.Normalize(horizFwd) : Vector3.UnitZ;
                float fwdSpd = Vector3.Dot(pkt.LocalVel, effFwd);
                float horizSpd = MathF.Sqrt(pkt.LocalVel.X * pkt.LocalVel.X + pkt.LocalVel.Z * pkt.LocalVel.Z);
                return MatchRules.IsWheeledHandbrakeDrifting(
                    local.Grid.Spec,
                    _lastAckedInput.Brake,
                    horizSpd,
                    fwdSpd,
                    local.DriveGearSign,
                    _lastAckedInput.Throttle,
                    _lastAckedInput.Steer,
                    groundedCorners: 1,
                    scrambleActive: pkt.LocalIsScrambling)
                    ? 0.28f
                    : 0f;
            }
            if (_lastAckedInput.Throttle < -0.10f)
            {
                return 0f;
            }
            return baseTimer > 0f
                ? MathF.Max(0f, baseTimer - unpredictedServerTicks * ArenaSession.FixedDt)
                : 0f;
        }

        private void ApplyReplicatedTargetLockFromCorePvs(ContenderState local, DecodedCorePvsSnapshot pkt)
        {
            _lastCorePvsSimTick = pkt.SimTick;
            var tl = local.TargetLock;
            tl.IncomingMissileLock = (pkt.TargetLockFlags & 0x02) != 0;

            if (pkt.AuthoritativeLockedTargetStableId == 0)
            {
                _sameFrameTelemetry = null;
                _sameFrameTelemetryTick = 0;
                if (tl.LockedStableId != 0)
                {
                    tl.Clear();
                }
                return;
            }

            if (tl.LockedStableId != pkt.AuthoritativeLockedTargetStableId)
            {
                tl.Clear();
                tl.LockedStableId = pkt.AuthoritativeLockedTargetStableId;
            }

            if (TargetStableIds.TryDecode(pkt.AuthoritativeLockedTargetStableId, out var kind, out int entId))
            {
                tl.Kind = kind;
                tl.EntityId = entId;
            }

            tl.LockProgress = pkt.LockProgressByte / 255f;
            bool liveLos = (pkt.TargetLockFlags & 0x01) != 0;
            tl.HasLiveLos = liveLos;

            if (!liveLos)
            {
                // PVS-honest freeze: NEVER touch LastKnown* when HasLiveLos == false!
                tl.LosLostGraceRemaining = ((pkt.TargetLockFlags >> 2) & 0x3F) * 0.05f;
                return;
            }

            tl.LosLostGraceRemaining = TargetLockState.DefaultLosLostGraceSeconds;

            if (tl.Kind == TargetKind.Contender)
            {
                for (int i = 0; i < pkt.Contenders.Count; i++)
                {
                    var nc = pkt.Contenders[i];
                    if (nc.SlotId != tl.EntityId) continue;
                    tl.LastKnownX = nc.Pos.X;
                    tl.LastKnownY = nc.Pos.Y;
                    tl.LastKnownZ = nc.Pos.Z;
                    tl.LastKnownVelX = nc.Vel.X;
                    tl.LastKnownVelY = nc.Vel.Y;
                    tl.LastKnownVelZ = nc.Vel.Z;
                    tl.LastKnownMaxThermalRatio = nc.MaxThermalRatio;
                    if (tl.EntityId >= 0 && tl.EntityId < _viewState.Contenders.Count && IsContenderVisible(tl.EntityId))
                    {
                        var vc = _viewState.Contenders[tl.EntityId];
                        if (string.IsNullOrEmpty(tl.LastKnownName)) tl.LastKnownName = vc.Name;
                        if (string.IsNullOrEmpty(tl.LastKnownChassisId)) tl.LastKnownChassisId = vc.Grid.Spec.Id;
                        if (tl.LastKnownMaxCoreHp <= 0f)
                        {
                            tl.LastKnownMaxCoreHp = vc.Grid.MaxCoreHp;
                            tl.LastKnownCoreHp = vc.Grid.MaxCoreHp * nc.CoreHpRatio;
                        }
                    }
                    break;
                }
            }
            else if (tl.Kind == TargetKind.Spectator)
            {
                for (int i = 0; i < pkt.CombatSpectators.Count; i++)
                {
                    var ns = pkt.CombatSpectators[i];
                    if (ns.Id != tl.EntityId) continue;
                    tl.LastKnownX = ns.Pos.X;
                    tl.LastKnownY = ns.Pos.Y;
                    tl.LastKnownZ = ns.Pos.Z;
                    tl.LastKnownVelX = ns.Vel.X;
                    tl.LastKnownVelY = ns.Vel.Y;
                    tl.LastKnownVelZ = ns.Vel.Z;
                    var specs = _viewState.Spectators.Spectators;
                    if (tl.EntityId >= 0 && tl.EntityId < specs.Count && specs[tl.EntityId].Grid.MaxCoreHp > 0f && tl.LastKnownMaxCoreHp <= 0f)
                    {
                        tl.LastKnownCoreHp = specs[tl.EntityId].Grid.CoreHp;
                        tl.LastKnownMaxCoreHp = specs[tl.EntityId].Grid.MaxCoreHp;
                    }
                    break;
                }
            }

            if (_sameFrameTelemetry is { } pendingTel &&
                pendingTel.TargetStableId == tl.LockedStableId &&
                _sameFrameTelemetryTick >= pkt.SimTick)
            {
                ApplyLockedTargetTelemetry(local, pendingTel, _sameFrameTelemetryTick);
                _sameFrameTelemetry = null;
                _sameFrameTelemetryTick = 0;
            }
        }

        private void ApplyLockedTargetTelemetry(ContenderState local, LockedTargetTelemetryEvent tel, uint simTick)
        {
            if (tel.TargetStableId == 0)
            {
                return;
            }
            var tl = local.TargetLock;
            // CorePvs is the sole authority for LockedStableId: NEVER re-arm a cleared lock from telemetry!
            if (tl.LockedStableId == 0)
            {
                if (simTick > _lastCorePvsSimTick)
                {
                    _sameFrameTelemetry = tel;
                    _sameFrameTelemetryTick = simTick;
                }
                return;
            }
            if (tl.LockedStableId != tel.TargetStableId || !tl.HasLiveLos)
            {
                return;
            }

            tl.LastKnownName = tel.Name ?? string.Empty;
            tl.LastKnownChassisId = tel.ChassisId ?? string.Empty;
            tl.LastKnownCoreHp = tel.CoreHp;
            tl.LastKnownMaxCoreHp = tel.MaxCoreHp;
            tl.LastKnownVelX = tel.VelX;
            tl.LastKnownVelY = tel.VelY;
            tl.LastKnownVelZ = tel.VelZ;
            tl.LastKnownMaxThermalRatio = tel.MaxThermalRatio;
            tl.CopyArmorBytes(tel.ArmorBytes);

            if (tl.Kind == TargetKind.Contender && tl.EntityId >= 0 && tl.EntityId < _viewState.Contenders.Count && IsContenderVisible(tl.EntityId))
            {
                var vc = _viewState.Contenders[tl.EntityId];
                tl.LastKnownX = vc.X;
                tl.LastKnownY = vc.Y;
                tl.LastKnownZ = vc.Z;
            }
            else if (tl.Kind == TargetKind.Spectator)
            {
                var specs = _viewState.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    if (specs[i].Id == tl.EntityId && IsSpectatorVisible(specs[i].Id))
                    {
                        tl.LastKnownX = specs[i].X;
                        tl.LastKnownY = specs[i].Y;
                        tl.LastKnownZ = specs[i].Z;
                        break;
                    }
                }
            }
        }

        private void SyncPredictionTileWindows(float centerX, float centerZ, bool rebuildDirtyResident)
        {
            if (_predWorld is null)
            {
                return;
            }

            bool deferredDirty = false;
            if (_viewState.Terrain.IsHeightmapMode)
            {
                deferredDirty |= _predTileSync.SyncWindow(_predWorld, _viewState.Terrain, centerX, centerZ, halfTileRadius: 1, rebuildDirtyResident);
            }
            if (_viewState.SionCity is not null)
            {
                deferredDirty |= _predTileSync.SyncBuildingWindow(_predWorld, _viewState.SionCity, centerX, centerZ, halfTileRadius: 1, rebuildDirtyResident);
            }
            if (_viewState.SionTrees is not null)
            {
                deferredDirty |= _predTileSync.SyncTreeWindow(_predWorld, _viewState.SionTrees, centerX, centerZ, halfTileRadius: 1, rebuildDirtyResident);
            }
            if (_viewState.SionFloodlights is not null)
            {
                deferredDirty |= _predTileSync.SyncFloodlightWindow(_predWorld, _viewState.SionFloodlights, centerX, centerZ, halfTileRadius: 1, rebuildDirtyResident);
            }
            if (_viewState.SionMap is { Ground.PopulatedTileCount: > 0 })
            {
                _predTileSync.SyncStreetWindow(_predWorld, _viewState.SionMap.Ground, centerX, centerZ, halfTileRadius: 1);
            }
            else if (_viewState.SionMap is { Streets.PopulatedTileCount: > 0 })
            {
                _predTileSync.SyncStreetWindow(_predWorld, _viewState.SionMap.Streets, centerX, centerZ, halfTileRadius: 1);
            }
            if (deferredDirty)
            {
                _hasPendingDirtyPredTiles = true;
            }
        }

        private void FlushPendingPredictionTiles(int maxTilesPerTick)
        {
            if (_predWorld is null || maxTilesPerTick <= 0)
            {
                LastPredictionTileFlushCount = 0;
                return;
            }

            int totalFlushed = 0;
            bool hitCap = false;
            var local = LocalContender;
            Span<(float X, float Z)> focusPoints = stackalloc (float X, float Z)[1];
            focusPoints[0] = (local.X, local.Z);

            ReclaimPredWorldTombstones();

            if (_viewState.Terrain.IsHeightmapMode && totalFlushed < maxTilesPerTick)
            {
                int remaining = maxTilesPerTick - totalFlushed;
                int flushed = _predTileSync.FlushDirtyHeightfields(_predWorld, _viewState.Terrain, remaining);
                totalFlushed += flushed;
                if (flushed >= remaining) hitCap = true;
            }

            if (_viewState.SionCity is not null && totalFlushed < maxTilesPerTick)
            {
                ReclaimPredWorldTombstones();
                int remaining = maxTilesPerTick - totalFlushed;
                int flushed = _predTileSync.FlushDirtyBuildingTiles(_predWorld, _viewState.SionCity, remaining, focusPoints);
                totalFlushed += flushed;
                if (flushed >= remaining) hitCap = true;
            }

            if (_viewState.SionTrees is not null && totalFlushed < maxTilesPerTick)
            {
                ReclaimPredWorldTombstones();
                int remaining = maxTilesPerTick - totalFlushed;
                int flushed = _predTileSync.FlushDirtyTreeTiles(_predWorld, _viewState.SionTrees, remaining);
                totalFlushed += flushed;
                if (flushed >= remaining) hitCap = true;
            }

            if (_viewState.SionFloodlights is not null && totalFlushed < maxTilesPerTick)
            {
                ReclaimPredWorldTombstones();
                int remaining = maxTilesPerTick - totalFlushed;
                int flushed = _predTileSync.FlushDirtyFloodlightTiles(_predWorld, _viewState.SionFloodlights, remaining);
                totalFlushed += flushed;
                if (flushed >= remaining) hitCap = true;
            }

            ReclaimPredWorldTombstones();
            LastPredictionTileFlushCount = totalFlushed;
            _hasPendingDirtyPredTiles = hitCap || totalFlushed >= maxTilesPerTick;
        }

        private string ResolveLocalSionAssetFingerprint()
        {
            if (DebugSionAssetFingerprintOverride is not null)
            {
                return DebugSionAssetFingerprintOverride;
            }
            if (_viewState.SionMap is not null && !string.IsNullOrWhiteSpace(_viewState.SionMap.AssetFingerprint))
            {
                return _viewState.SionMap.AssetFingerprint;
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

        private bool TryValidateInitialMatchStateMapHash(InitialMatchStateDto? dto, out string? mismatchReason)
        {
            if (dto is null || (ArenaMapKind)dto.MapKind != ArenaMapKind.Sion)
            {
                mismatchReason = null;
                return true;
            }

            string localHash = ResolveLocalSionAssetFingerprint();
            if (string.IsNullOrWhiteSpace(dto.MapAssetHash) ||
                string.IsNullOrWhiteSpace(localHash) ||
                !string.Equals(dto.MapAssetHash, localHash, StringComparison.Ordinal))
            {
                mismatchReason =
                    $"Sion map asset mismatch (server='{(string.IsNullOrWhiteSpace(dto.MapAssetHash) ? "<empty>" : dto.MapAssetHash)}', local='{(string.IsNullOrWhiteSpace(localHash) ? "<empty>" : localHash)}').";
                return false;
            }

            mismatchReason = null;
            return true;
        }

        private static Quaternion NormalizeQuat(Quaternion q) =>
            q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q);

        public void Dispose()
        {
            if (_disposed) return;
            DisconnectGracefully("Disposed");
            _disposed = true;
            _cts.Cancel();
            try { _schemaStream?.Dispose(); } catch { }
            try { _conn?.Dispose(); } catch { }
            try { _endpoint.Dispose(); } catch { }
            try { _runtime.Dispose(); } catch { }
            try { _identity.Dispose(); } catch { }
            _cts.Dispose();
            _predTileSync.Dispose();
            _predWorld?.Dispose();
        }
    }
}
