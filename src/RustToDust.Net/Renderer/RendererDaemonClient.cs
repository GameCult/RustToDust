using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using RustToDust.Core;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// On-demand snapshot producer consumed by <see cref="RendererStreamHandle.RenderBatchAsync"/>
    /// so the client can automatically issue a <see cref="RenderSnapshotKind.Delta"/> and
    /// transparently fall back to a <see cref="RenderSnapshotKind.Keyframe"/> if the daemon
    /// evicted the stream or requests a resync.
    /// </summary>
    public sealed class RenderSnapshotSource
    {
        private readonly Func<uint, RenderMatchSnapshotDto> _captureKeyframe;
        private readonly Func<uint, RenderMatchSnapshotDto> _captureDelta;

        public uint MatchGeneration { get; }

        public RenderSnapshotSource(
            uint matchGeneration,
            Func<uint, RenderMatchSnapshotDto> captureKeyframe,
            Func<uint, RenderMatchSnapshotDto> captureDelta)
        {
            MatchGeneration = matchGeneration;
            _captureKeyframe = captureKeyframe ?? throw new ArgumentNullException(nameof(captureKeyframe));
            _captureDelta = captureDelta ?? throw new ArgumentNullException(nameof(captureDelta));
        }

        public RenderMatchSnapshotDto CaptureKeyframe(uint snapshotSeq) => _captureKeyframe(snapshotSeq);
        public RenderMatchSnapshotDto CaptureDelta(uint snapshotSeq) => _captureDelta(snapshotSeq);

        public static RenderSnapshotSource FromSession(
            IClientArenaSession session,
            uint matchGeneration = 1,
            IReadOnlyList<ISimEvent>? recentEvents = null,
            bool includeGroundDrops = false)
        {
            ArgumentNullException.ThrowIfNull(session);
            return new RenderSnapshotSource(
                matchGeneration,
                seq => RenderSnapshotBuilder.CaptureKeyframe(session, seq, matchGeneration, recentEvents),
                seq => RenderSnapshotBuilder.CaptureDelta(session, seq, matchGeneration, recentEvents, includeGroundDrops));
        }

        public static RenderSnapshotSource FromMatchState(
            MatchState state,
            int localContenderId = 0,
            uint matchGeneration = 1,
            IReadOnlyList<ISimEvent>? recentEvents = null,
            WalkerSnapshotSampler? walkerSampler = null,
            bool includeGroundDrops = false)
        {
            ArgumentNullException.ThrowIfNull(state);
            return new RenderSnapshotSource(
                matchGeneration,
                seq => RenderSnapshotBuilder.CaptureKeyframe(state, localContenderId, seq, matchGeneration, recentEvents, walkerSampler),
                seq => RenderSnapshotBuilder.CaptureDelta(state, localContenderId, seq, matchGeneration, recentEvents, walkerSampler, includeGroundDrops));
        }
    }

    public sealed class RendererDaemonClientOptions
    {
        public required IPEndPoint Endpoint { get; init; }
        public QuicPeerId? ExpectedServerPeerId { get; init; }
        public byte[]? ClientRpkSeed { get; init; }
        public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public bool AllowInsecureUnpinnedLoopbackOnly { get; init; }

        public static RendererDaemonClientOptions FromEndpoint(
            string endpointUri,
            string? explicitRpkHex = null,
            int defaultPort = 4090,
            bool allowInsecureLoopback = false,
            byte[]? clientRpkSeed = null,
            TimeSpan? requestTimeout = null)
        {
            if (!EndpointPinParser.TryParse(endpointUri, defaultPort, out ParsedEndpointPin parsed, out string? parseError))
            {
                throw new FormatException(parseError ?? $"Invalid renderer daemon endpoint '{endpointUri}'.");
            }

            IPAddress ip = ResolveHostToIp(parsed.Host);
            QuicPeerId? expectedPeerId = parsed.PinnedPeerId;

            if (!string.IsNullOrWhiteSpace(explicitRpkHex))
            {
                if (!QuicPeerId.TryParse(explicitRpkHex.Trim(), out QuicPeerId explicitPin) || !explicitPin.IsValid)
                {
                    throw new FormatException("Malformed explicit RPK peer id (expected 64 hexadecimal characters).");
                }
                if (expectedPeerId.HasValue && expectedPeerId.Value != explicitPin)
                {
                    throw new InvalidOperationException(
                        $"Conflicting server RPK pins: URI specified '{expectedPeerId.Value.ToHex()}' but explicitRpkHex specified '{explicitPin.ToHex()}'.");
                }
                expectedPeerId = explicitPin;
            }

            if (!expectedPeerId.HasValue)
            {
                if (!(allowInsecureLoopback && IPAddress.IsLoopback(ip)))
                {
                    throw new InvalidOperationException(
                        $"RendererDaemonClient requires a pinned 64-hex QuicPeerId for '{parsed.Host}:{parsed.Port}' " +
                        "(use 'host:port@<64-hex>' or explicitRpkHex; unpinned connections are only allowed on loopback with allowInsecureLoopback=true).");
                }
            }

            return new RendererDaemonClientOptions
            {
                Endpoint = new IPEndPoint(ip, parsed.Port),
                ExpectedServerPeerId = expectedPeerId,
                ClientRpkSeed = clientRpkSeed,
                RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15),
                AllowInsecureUnpinnedLoopbackOnly = allowInsecureLoopback
            };
        }

        private static IPAddress ResolveHostToIp(string host)
        {
            if (IPAddress.TryParse(host, out IPAddress? ip))
            {
                return ip;
            }
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return IPAddress.Loopback;
            }

            IPAddress[] addresses = Dns.GetHostAddresses(host);
            if (addresses.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }
            foreach (IPAddress addr in addresses)
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork)
                {
                    return addr;
                }
            }
            return addresses[0];
        }
    }

    /// <summary>
    /// CultNet QUIC client for the offscreen Godot renderer daemon.
    /// Pins the daemon's RFC 7250 Ed25519 RPK <see cref="QuicPeerId"/> by default and opens
    /// one bidirectional QUIC stream per <see cref="RenderBatchRequest"/> RPC.
    /// </summary>
    public sealed class RendererDaemonClient : IAsyncDisposable
    {
        private readonly RendererDaemonClientOptions _options;
        private readonly QuicRuntime _runtime;
        private readonly QuicRpkIdentity _identity;
        private readonly QuicEndpoint _endpoint;
        private readonly SemaphoreSlim _connectGate = new(1, 1);
        private QuicConnection? _connection;
        private int _nextMsgSeq;
        private int _disposed;

        public RendererDaemonClient(RendererDaemonClientOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (options.Endpoint is null)
            {
                throw new ArgumentException("RendererDaemonClientOptions.Endpoint cannot be null.", nameof(options));
            }
            if (options.RequestTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout must be positive.");
            }

            QuicTrustPolicy trustPolicy;
            if (options.ExpectedServerPeerId.HasValue)
            {
                if (!options.ExpectedServerPeerId.Value.IsValid)
                {
                    throw new ArgumentException("ExpectedServerPeerId is invalid.", nameof(options));
                }
                trustPolicy = QuicTrustPolicy.Pinned(options.ExpectedServerPeerId.Value);
            }
            else if (options.AllowInsecureUnpinnedLoopbackOnly && IPAddress.IsLoopback(options.Endpoint.Address))
            {
                trustPolicy = QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
            }
            else
            {
                throw new InvalidOperationException(
                    "RendererDaemonClient requires ExpectedServerPeerId unless AllowInsecureUnpinnedLoopbackOnly is true on a loopback endpoint.");
            }

            if (options.ClientRpkSeed is { Length: > 0 } && options.ClientRpkSeed.Length != QuicRpkIdentity.SeedSize)
            {
                throw new ArgumentException(
                    $"ClientRpkSeed must be {QuicRpkIdentity.SeedSize} bytes, got {options.ClientRpkSeed.Length}.",
                    nameof(options));
            }

            _identity = options.ClientRpkSeed is { Length: QuicRpkIdentity.SeedSize }
                ? QuicRpkIdentity.FromSeed(options.ClientRpkSeed)
                : QuicRpkIdentity.Generate();

            _runtime = new QuicRuntime();
            try
            {
                var bindEp = new IPEndPoint(
                    options.Endpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
                    0);
                _endpoint = QuicEndpoint.BindClient(_runtime, bindEp, _identity, trustPolicy);
            }
            catch
            {
                _runtime.Dispose();
                _identity.Dispose();
                throw;
            }
        }

        public QuicPeerId LocalPeerId => _identity.PeerId;
        public IPEndPoint RemoteEndPoint => _options.Endpoint;

        public RendererStreamHandle OpenStream(StreamId id)
        {
            if (id.IsEmpty)
            {
                throw new ArgumentException("StreamId cannot be empty.", nameof(id));
            }
            return new RendererStreamHandle(this, id);
        }

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            using var timeoutCts = CreateLinkedTimeoutCts(ct);
            _ = await EnsureConnectedAsync(timeoutCts.Token).ConfigureAwait(false);
        }

        internal async Task<RenderBatchResponse> SendBatchAsync(RenderBatchRequest request, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentNullException.ThrowIfNull(request);

            using var timeoutCts = CreateLinkedTimeoutCts(ct);
            CancellationToken linkedCt = timeoutCts.Token;

            QuicConnection conn = await EnsureConnectedAsync(linkedCt).ConfigureAwait(false);
            using QuicStream stream = await conn.OpenBidirectionalStreamAsync(linkedCt).ConfigureAwait(false);

            uint msgSeq = unchecked((uint)Interlocked.Increment(ref _nextMsgSeq));
            byte[] reqBytes = RendererDaemonCodec.SerializeRequest(request);
            await RenderStreamFraming.WriteMessageAsync(stream, msgSeq, reqBytes, fin: true, linkedCt).ConfigureAwait(false);

            var respFrame = await RenderStreamFraming.ReadMessageAsync(stream, linkedCt).ConfigureAwait(false);
            if (!respFrame.HasValue)
            {
                throw new EndOfStreamException("Renderer daemon closed RPC stream before sending a response.");
            }

            return RendererDaemonCodec.DeserializeResponse(respFrame.Value.Payload);
        }

        private async Task<QuicConnection> EnsureConnectedAsync(CancellationToken ct)
        {
            QuicConnection? existing = Volatile.Read(ref _connection);
            if (existing is { IsConnected: true, IsClosed: false })
            {
                return existing;
            }

            await _connectGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_connection is { IsConnected: true, IsClosed: false })
                {
                    return _connection;
                }

                _connection?.Dispose();
                _connection = null;

                QuicConnection conn = await _endpoint.ConnectAsync(
                    _options.Endpoint,
                    _options.ExpectedServerPeerId,
                    cancellationToken: ct).ConfigureAwait(false);
                _connection = conn;
                return conn;
            }
            finally
            {
                _connectGate.Release();
            }
        }

        private CancellationTokenSource CreateLinkedTimeoutCts(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.RequestTimeout);
            return cts;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _connectGate.WaitAsync().ConfigureAwait(false);
            try
            {
                try { _connection?.Close(0, "client_dispose"); } catch { }
                _connection?.Dispose();
                _connection = null;
            }
            finally
            {
                _connectGate.Release();
            }

            _endpoint.Dispose();
            _runtime.Dispose();
            _identity.Dispose();
            _connectGate.Dispose();
        }
    }

    /// <summary>
    /// Logical stream handle tracking the last sent match generation and snapshot sequence.
    /// Automatically upgrades to a Keyframe on first send, generation change, or when the
    /// daemon responds with <see cref="RenderStatus.NeedKeyframe"/> (transparent single retry).
    /// </summary>
    public sealed class RendererStreamHandle
    {
        private readonly RendererDaemonClient _client;
        private readonly SemaphoreSlim _streamGate = new(1, 1);

        internal RendererStreamHandle(RendererDaemonClient client, StreamId streamId)
        {
            _client = client;
            StreamId = streamId;
        }

        public StreamId StreamId { get; }
        public uint LastSentMatchGeneration { get; private set; }
        public uint LastSentSeq { get; private set; }
        public bool HasSentKeyframe { get; private set; }
        public int KeyframeRetryCount { get; private set; }

        public async Task<RenderBatchResponse> RenderBatchAsync(
            RenderSnapshotSource source,
            IReadOnlyList<RenderCameraSpec> cameras,
            RenderOutputSpec output,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(cameras);
            ArgumentNullException.ThrowIfNull(output);

            await _streamGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool sendKeyframe = !HasSentKeyframe || source.MatchGeneration != LastSentMatchGeneration;
                uint seq = LastSentSeq + 1;
                RenderMatchSnapshotDto snapshot = sendKeyframe
                    ? source.CaptureKeyframe(seq)
                    : source.CaptureDelta(seq);

                var cameraList = cameras is List<RenderCameraSpec> list ? list : new List<RenderCameraSpec>(cameras);
                var req = new RenderBatchRequest
                {
                    ProtocolVersion = RenderBatchRequest.CurrentProtocolVersion,
                    StreamId = StreamId.Value,
                    Snapshot = snapshot,
                    Cameras = cameraList,
                    Output = output
                };

                RenderBatchResponse response = await _client.SendBatchAsync(req, ct).ConfigureAwait(false);

                if (response.Status == RenderStatus.NeedKeyframe && !sendKeyframe)
                {
                    KeyframeRetryCount++;
                    seq = LastSentSeq + 1;
                    RenderMatchSnapshotDto keyframeSnap = source.CaptureKeyframe(seq);
                    var retryReq = new RenderBatchRequest
                    {
                        ProtocolVersion = RenderBatchRequest.CurrentProtocolVersion,
                        StreamId = StreamId.Value,
                        Snapshot = keyframeSnap,
                        Cameras = cameraList,
                        Output = output
                    };
                    response = await _client.SendBatchAsync(retryReq, ct).ConfigureAwait(false);
                }

                if (response.Status == RenderStatus.Ok)
                {
                    HasSentKeyframe = true;
                    LastSentMatchGeneration = source.MatchGeneration;
                    LastSentSeq = seq;
                }

                return response;
            }
            finally
            {
                _streamGate.Release();
            }
        }
    }
}
