using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Hamr;
using GameCult.Networking.Quic;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Net.Renderer;
using RustToDust.Ymir;
using RustToDust.Ymir.Hamr;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class RendererDaemonNetTests
    {
        [Fact]
        public async Task CultNetRpkSecurity_WrongServerPinFailsHandshake_AndNonLoopbackConfigFailsClosed()
        {
            // 1. Non-loopback server without allowlist or insecure opt-in must fail closed.
            Assert.Throws<InvalidOperationException>(() =>
                RendererDaemonServerSecurity.BuildServerTrustPolicy(
                    IPAddress.Any,
                    allowedClientPeers: null,
                    allowAnyClientRpkInsecure: false,
                    out _));

            Assert.Throws<InvalidOperationException>(() =>
                RendererDaemonServerSecurity.BuildServerTrustPolicy(
                    IPAddress.Parse("192.168.1.50"),
                    Array.Empty<QuicPeerId>(),
                    allowAnyClientRpkInsecure: false,
                    out _));

            // 2. Client options without RPK pin must fail closed on non-loopback (and on loopback without opt-in).
            Assert.Throws<InvalidOperationException>(() =>
                RendererDaemonClientOptions.FromEndpoint("192.168.1.50:4090", allowInsecureLoopback: true));
            Assert.Throws<InvalidOperationException>(() =>
                RendererDaemonClientOptions.FromEndpoint("127.0.0.1:4090", allowInsecureLoopback: false));

            // 3. Real loopback QUIC handshake with wrong 64-hex server QuicPeerId must fail.
            using var serverRuntime = new QuicRuntime();
            using var serverIdentity = QuicRpkIdentity.Generate();
            using var wrongIdentity = QuicRpkIdentity.Generate();
            Assert.NotEqual(serverIdentity.PeerId, wrongIdentity.PeerId);

            QuicTrustPolicy serverPolicy = RendererDaemonServerSecurity.BuildServerTrustPolicy(
                IPAddress.Loopback,
                allowedClientPeers: null,
                allowAnyClientRpkInsecure: false,
                out bool isLoopbackOpen);
            Assert.True(isLoopbackOpen);

            using var serverEndpoint = QuicEndpoint.BindServer(
                serverRuntime,
                new IPEndPoint(IPAddress.Loopback, 0),
                serverIdentity,
                serverPolicy);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task acceptTask = Task.Run(async () =>
            {
                try
                {
                    using var conn = await serverEndpoint.AcceptAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Expected on failed handshake or cancellation.
                }
            });

            string wrongUri = $"127.0.0.1:{serverEndpoint.BoundPort}@{wrongIdentity.PeerId.ToHex()}";
            var clientOpts = RendererDaemonClientOptions.FromEndpoint(
                wrongUri,
                requestTimeout: TimeSpan.FromSeconds(3));

            await using var client = new RendererDaemonClient(clientOpts);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await client.ConnectAsync(cts.Token));

            cts.Cancel();
            await acceptTask;
        }

        [Fact]
        public async Task RenderStreamFraming_6_2MB_RawRgb24_ByteExactOverLoopbackQuic_AndOversizedFailsClosed()
        {
            const int rgb24Bytes1080p = 1920 * 1080 * 3; // 6,220,800 bytes (~6.2 MB, 24 chunks @ 256 KiB)
            byte[] payload = new byte[rgb24Bytes1080p];
            RandomNumberGenerator.Fill(payload);

            using var serverRuntime = new QuicRuntime();
            using var serverId = QuicRpkIdentity.Generate();
            using var serverEp = QuicEndpoint.BindServer(
                serverRuntime,
                new IPEndPoint(IPAddress.Loopback, 0),
                serverId,
                QuicTrustPolicy.AllowAnyRpkInsecureOptIn());

            using var clientRuntime = new QuicRuntime();
            using var clientId = QuicRpkIdentity.Generate();
            using var clientEp = QuicEndpoint.BindClient(
                clientRuntime,
                new IPEndPoint(IPAddress.Loopback, 0),
                clientId,
                QuicTrustPolicy.Pinned(serverId.PeerId));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            Task<(uint Seq, byte[] Data)> serverReadTask = Task.Run(async () =>
            {
                using QuicConnection? conn = await serverEp.AcceptAsync(cts.Token).ConfigureAwait(false);
                Assert.NotNull(conn);
                using QuicStream? stream = await conn!.AcceptStreamAsync(cts.Token).ConfigureAwait(false);
                Assert.NotNull(stream);
                var msg = await RenderStreamFraming.ReadMessageAsync(stream!, cts.Token).ConfigureAwait(false);
                Assert.True(msg.HasValue);
                return msg!.Value;
            });

            using QuicConnection clientConn = await clientEp.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, serverEp.BoundPort),
                serverId.PeerId,
                cancellationToken: cts.Token);

            using QuicStream clientStream = await clientConn.OpenBidirectionalStreamAsync(cts.Token);

            // Fail-closed: > 16 MiB must be rejected before writing.
            byte[] oversized = new byte[RenderStreamFraming.MaxMessageBytes + 1];
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await RenderStreamFraming.WriteMessageAsync(clientStream, 1, oversized, fin: false, cts.Token));

            // Fail-closed: empty payload must be rejected.
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await RenderStreamFraming.WriteMessageAsync(clientStream, 1, ReadOnlyMemory<byte>.Empty, fin: false, cts.Token));

            // Send 6.2 MB payload chunked via SendAsync.
            await RenderStreamFraming.WriteMessageAsync(clientStream, 42, payload, fin: true, cts.Token);

            var (receivedSeq, receivedBytes) = await serverReadTask;
            Assert.Equal(42u, receivedSeq);
            Assert.Equal(payload.Length, receivedBytes.Length);
            Assert.Equal(payload, receivedBytes);
        }

        [Fact]
        public async Task RendererDaemonClient_LruEviction_NeedKeyframeTransparentRetrySucceeds()
        {
            var matchA = new MatchState(seed: 101, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false, buildNavigation: false);
            var matchB = new MatchState(seed: 202, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false, buildNavigation: false);

            using var cache = new DaemonStreamCache(maxStreams: 1);
            using var serverRuntime = new QuicRuntime();
            using var serverIdentity = QuicRpkIdentity.Generate();
            using var serverEndpoint = QuicEndpoint.BindServer(
                serverRuntime,
                new IPEndPoint(IPAddress.Loopback, 0),
                serverIdentity,
                QuicTrustPolicy.AllowAnyRpkInsecureOptIn());

            int needKeyframeResponsesSent = 0;
            int totalRequestsHandled = 0;

            Exception? serverError = null;
            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Task serverLoop = Task.Run(async () =>
            {
                try
                {
                    using QuicConnection? conn = await serverEndpoint.AcceptAsync(serverCts.Token).ConfigureAwait(false);
                    if (conn is null)
                    {
                        return;
                    }

                    while (!serverCts.IsCancellationRequested && !conn.IsClosed)
                    {
                        QuicStream? rpcStream = await conn.AcceptStreamAsync(serverCts.Token).ConfigureAwait(false);
                        if (rpcStream is null)
                        {
                            break;
                        }

                        using (rpcStream)
                        {
                            var incoming = await RenderStreamFraming.ReadMessageAsync(rpcStream, serverCts.Token).ConfigureAwait(false);
                            if (!incoming.HasValue)
                            {
                                continue;
                            }

                            Interlocked.Increment(ref totalRequestsHandled);
                            RenderBatchRequest req = RendererDaemonCodec.DeserializeRequest(incoming.Value.Payload);
                            Assert.True(req.TryValidate(out _));

                            RenderBatchResponse resp;
                            if (!cache.TryApplySnapshot(new StreamId(req.StreamId), req.Snapshot, out SnapshotArenaSession? session, out _))
                            {
                                Interlocked.Increment(ref needKeyframeResponsesSent);
                                resp = new RenderBatchResponse
                                {
                                    Status = RenderStatus.NeedKeyframe,
                                    Error = "Stream evicted from LRU cache."
                                };
                            }
                            else
                            {
                                var frames = new List<RenderedFrameDto>(req.Cameras.Count);
                                foreach (var cam in req.Cameras)
                                {
                                    frames.Add(new RenderedFrameDto
                                    {
                                        CameraSlot = cam.CameraSlot,
                                        Width = req.Output.Width,
                                        Height = req.Output.Height,
                                        Format = req.Output.Format,
                                        Payload = new byte[] { 0x89, 0x50, 0x4E, 0x47, (byte)session!.LastSnapshotSeq },
                                        RenderMs = 1.5f,
                                        EncodeMs = 0.5f
                                    });
                                }
                                resp = new RenderBatchResponse
                                {
                                    Status = RenderStatus.Ok,
                                    Frames = frames,
                                    WorldSyncMs = 0.25f
                                };
                            }

                            byte[] respBytes = RendererDaemonCodec.SerializeResponse(resp);
                            await RenderStreamFraming.WriteMessageAsync(rpcStream, incoming.Value.MsgSeq, respBytes, fin: true, serverCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    serverError = ex;
                }
            });

            string connectUri = $"127.0.0.1:{serverEndpoint.BoundPort}@{serverIdentity.PeerId.ToHex()}";
            var clientOptions = RendererDaemonClientOptions.FromEndpoint(connectUri, requestTimeout: TimeSpan.FromSeconds(30));
            await using var client = new RendererDaemonClient(clientOptions);

            StreamId streamIdA = StreamId.FromName("match-stream-a");
            StreamId streamIdB = StreamId.FromName("match-stream-b");
            Assert.Equal(streamIdA, StreamId.FromName("match-stream-a"));
            Assert.NotEqual(streamIdA, streamIdB);

            RendererStreamHandle handleA = client.OpenStream(streamIdA);
            RendererStreamHandle handleB = client.OpenStream(streamIdB);

            var cameras = new[] { RenderCameraSpec.Chase(cameraSlot: 0, contenderId: 0) };
            var output = new RenderOutputSpec { Width = 320, Height = 180, Format = RenderOutputFormat.Png };

            // 1. Stream A initial Keyframe -> Ok
            RenderBatchResponse rA1 = await handleA.RenderBatchAsync(
                RenderSnapshotSource.FromMatchState(matchA, localContenderId: 0, matchGeneration: 1),
                cameras,
                output,
                serverCts.Token);
            Assert.Equal(RenderStatus.Ok, rA1.Status);
            Assert.Single(rA1.Frames);
            Assert.True(cache.ContainsStream(streamIdA));
            Assert.Equal(0, handleA.KeyframeRetryCount);

            // 2. Stream A Delta -> Ok
            RenderBatchResponse rA2 = await handleA.RenderBatchAsync(
                RenderSnapshotSource.FromMatchState(matchA, localContenderId: 0, matchGeneration: 1),
                cameras,
                output,
                serverCts.Token);
            Assert.Equal(RenderStatus.Ok, rA2.Status);
            Assert.Equal(2u, handleA.LastSentSeq);
            Assert.Equal(0, handleA.KeyframeRetryCount);

            // 3. Stream B Keyframe -> Ok, evicts Stream A because maxStreams == 1
            RenderBatchResponse rB1;
            try
            {
                rB1 = await handleB.RenderBatchAsync(
                    RenderSnapshotSource.FromMatchState(matchB, localContenderId: 0, matchGeneration: 1),
                    cameras,
                    output,
                    serverCts.Token);
            }
            catch (Exception ex) when (serverError is not null)
            {
                throw new AggregateException($"Client failed ({ex.Message}); serverError={serverError}", ex, serverError);
            }
            Assert.Equal(RenderStatus.Ok, rB1.Status);
            Assert.True(cache.ContainsStream(streamIdB));
            Assert.False(cache.ContainsStream(streamIdA));

            // 4. Stream A tries Delta -> server returns NeedKeyframe -> client transparently retries with Keyframe -> Ok!
            RenderBatchResponse rA3 = await handleA.RenderBatchAsync(
                RenderSnapshotSource.FromMatchState(matchA, localContenderId: 0, matchGeneration: 1),
                cameras,
                output,
                serverCts.Token);
            Assert.Equal(RenderStatus.Ok, rA3.Status);
            Assert.Single(rA3.Frames);
            Assert.Equal(1, Volatile.Read(ref needKeyframeResponsesSent));
            Assert.Equal(1, handleA.KeyframeRetryCount);
            Assert.True(cache.ContainsStream(streamIdA));
            Assert.False(cache.ContainsStream(streamIdB));
            Assert.Equal(5, Volatile.Read(ref totalRequestsHandled)); // A1 + A2 + B1 + A3(delta->NeedKeyframe) + A3(keyframe retry)

            serverCts.Cancel();
            await serverLoop;
        }

        [Fact]
        public void SnapshotArenaSession_CastStaticWorldRayClosest_NonFiniteOriginReturnsNoHit()
        {
            using var session = new SnapshotArenaSession(initialSeed: 42, initialMapKind: ArenaMapKind.Desert);
            var nanHit = session.CastStaticWorldRayClosest(new Vector3(float.NaN, 10f, 0f), new Vector3(0f, -20f, 0f));
            var infHit = session.CastStaticWorldRayClosest(new Vector3(0f, float.PositiveInfinity, 0f), new Vector3(0f, -20f, 0f));
            Assert.False(nanHit.Hit);
            Assert.False(infHit.Hit);
        }

        [Fact]
        public void RenderBatchRequest_TryValidate_RejectsOversizedRawRgb24Batch()
        {
            var dummySnap = new RenderMatchSnapshotDto { Kind = RenderSnapshotKind.Delta, SnapshotSeq = 1, MatchGeneration = 1 };

            // 3x 1920x1080x3 = 18,662,400 bytes > (16 MiB - 64 KiB) -> must fail validation.
            var oversizedReq = new RenderBatchRequest
            {
                StreamId = StreamId.NewRandom().Value,
                Snapshot = dummySnap,
                Cameras = new List<RenderCameraSpec>
                {
                    RenderCameraSpec.Chase(0, 0),
                    RenderCameraSpec.Chase(1, 1),
                    RenderCameraSpec.Chase(2, 2)
                },
                Output = new RenderOutputSpec { Width = 1920, Height = 1080, Format = RenderOutputFormat.RawRgb24 }
            };
            Assert.False(oversizedReq.TryValidate(out string? err));
            Assert.NotNull(err);
            Assert.Contains("RawRgb24", err, StringComparison.Ordinal);

            // 1x 1920x1080x3 = 6,220,800 bytes <= budget -> valid.
            var validReq = new RenderBatchRequest
            {
                StreamId = StreamId.NewRandom().Value,
                Snapshot = dummySnap,
                Cameras = new List<RenderCameraSpec> { RenderCameraSpec.Chase(0, 0) },
                Output = new RenderOutputSpec { Width = 1920, Height = 1080, Format = RenderOutputFormat.RawRgb24 }
            };
            Assert.True(validReq.TryValidate(out string? okErr));
            Assert.Null(okErr);
        }

        [Fact]
        public void NullHamrHostBackend_VisionlessStepping_StepsSimulationWithoutDaemonOrPngs()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rtd-hamr-null-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                using var backend = new NullHamrHostBackend(
                    seed: 42,
                    mapKind: ArenaMapKind.Desert,
                    logInfo: _ => { },
                    logError: _ => { });
                using var host = new RustToDustHamrHost(
                    backend,
                    tempDir,
                    initialHull: "jackal",
                    initialSpawnX: null,
                    initialSpawnZ: null,
                    headlessTelemetry: true);

                var options = new HamrSessionOptions(host.SessionDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    LeftHandedCoordinates = false,
                    InitialSettleFrames = 0,
                    WindowEndSettleFrames = 0
                };
                var session = new HamrSession(host, options);
                Assert.True(host.SetupSession());
                session.BeginSession();

                // Pump until ready.json is written.
                string readyPath = Path.Combine(tempDir, "ready.json");
                for (int i = 0; i < 20 && !File.Exists(readyPath); i++)
                {
                    session.StepProcessFrame(ArenaSession.FixedDt);
                }
                Assert.True(File.Exists(readyPath));
                Assert.True(session.IsSimulationPaused);

                float t0 = backend.Session!.ViewState.Time;

                // Issue a 0.25s step command via cmd_0001.json.
                string cmd1Path = Path.Combine(tempDir, "cmd_0001.json");
                string state1Path = Path.Combine(tempDir, "state_0001.json");
                File.WriteAllText(cmd1Path, "{\"duration_s\": 0.25}");

                var events = new List<ISimEvent>(32);
                var zeroInput = new PlayerInput(0f, 0f, 0f, 0f, false, false, false);
                bool stepped = false;
                for (int iter = 0; iter < 400; iter++)
                {
                    if (!session.IsSimulationPaused)
                    {
                        session.StepSimulationTick(ArenaSession.FixedDt);
                        backend.Session.SubmitLocalInput(in zeroInput, isPhysicsTick: true);
                        events.Clear();
                        backend.Session.DrainSimEvents(events);
                        if (events.Count > 0)
                        {
                            host.RecordSimEvents(events);
                        }
                        host.CollectAfterPhysicsStep();
                        stepped = true;
                    }
                    session.StepProcessFrame(ArenaSession.FixedDt);
                    if (stepped && File.Exists(state1Path) && session.IsSimulationPaused)
                    {
                        break;
                    }
                }

                Assert.True(stepped);
                Assert.True(File.Exists(state1Path));
                Assert.True(session.IsSimulationPaused);
                Assert.True(backend.Session.ViewState.Time > t0 + 0.1f);
                Assert.Equal("jackal", backend.Session.LocalContender.Grid.Spec.Id);
                Assert.Empty(Directory.GetFiles(tempDir, "*.png", SearchOption.AllDirectories));

                // Issue quit command via cmd_0002.json.
                File.WriteAllText(Path.Combine(tempDir, "cmd_0002.json"), "{\"duration_s\": 0.0, \"quit\": true}");
                for (int i = 0; i < 40 && !host.QuitRequested; i++)
                {
                    session.StepProcessFrame(ArenaSession.FixedDt);
                }

                Assert.True(host.QuitRequested);
                Assert.Equal(0, host.ExitCode);
                Assert.True(backend.QuitRequested);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task RendererDaemonHamrBackend_CaptureFramePng_StreamsToLoopbackDaemonAndWritesAtomicPng()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rtd-hamr-daemon-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            using var serverRuntime = new QuicRuntime();
            using var serverIdentity = QuicRpkIdentity.Generate();
            using var serverEndpoint = QuicEndpoint.BindServer(
                serverRuntime,
                new IPEndPoint(IPAddress.Loopback, 0),
                serverIdentity,
                QuicTrustPolicy.AllowAnyRpkInsecureOptIn());

            var receivedCameraKinds = new List<RenderCameraKind>();
            byte[] fakePng1 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01 };
            byte[] fakePng2 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x02 };

            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task serverTask = Task.Run(async () =>
            {
                try
                {
                    using QuicConnection? conn = await serverEndpoint.AcceptAsync(serverCts.Token).ConfigureAwait(false);
                    if (conn is null)
                    {
                        return;
                    }

                    int reqNum = 0;
                    while (!serverCts.IsCancellationRequested && !conn.IsClosed)
                    {
                        QuicStream? rpcStream = await conn.AcceptStreamAsync(serverCts.Token).ConfigureAwait(false);
                        if (rpcStream is null)
                        {
                            break;
                        }

                        using (rpcStream)
                        {
                            var incoming = await RenderStreamFraming.ReadMessageAsync(rpcStream, serverCts.Token).ConfigureAwait(false);
                            if (!incoming.HasValue)
                            {
                                continue;
                            }

                            RenderBatchRequest req = RendererDaemonCodec.DeserializeRequest(incoming.Value.Payload);
                            Assert.True(req.TryValidate(out _));
                            reqNum++;
                            receivedCameraKinds.Add(req.Cameras[0].Kind);

                            var resp = new RenderBatchResponse
                            {
                                Status = RenderStatus.Ok,
                                WorldSyncMs = 0.4f,
                                Frames = new List<RenderedFrameDto>
                                {
                                    new()
                                    {
                                        CameraSlot = 0,
                                        Width = req.Output.Width,
                                        Height = req.Output.Height,
                                        Format = RenderOutputFormat.Png,
                                        Payload = reqNum == 1 ? fakePng1 : fakePng2,
                                        RenderMs = 2.1f,
                                        EncodeMs = 0.7f
                                    }
                                }
                            };
                            byte[] respBytes = RendererDaemonCodec.SerializeResponse(resp);
                            await RenderStreamFraming.WriteMessageAsync(rpcStream, incoming.Value.MsgSeq, respBytes, fin: true, serverCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            try
            {
                string connectUri = $"127.0.0.1:{serverEndpoint.BoundPort}@{serverIdentity.PeerId.ToHex()}";
                var clientOpts = RendererDaemonClientOptions.FromEndpoint(connectUri, requestTimeout: TimeSpan.FromSeconds(20));
                await using var client = new RendererDaemonClient(clientOpts);
                RendererStreamHandle streamHandle = client.OpenStream(StreamId.FromName("hamr-backend-test"));

                var outputSpec = new RenderOutputSpec { Width = 320, Height = 180, Format = RenderOutputFormat.Png };
                using var backend = new RendererDaemonHamrBackend(
                    seed: 42,
                    mapKind: ArenaMapKind.Desert,
                    streamHandle,
                    outputSpec,
                    overlayMode: RenderOverlayMode.Clean,
                    ct: serverCts.Token,
                    logInfo: _ => { },
                    logError: _ => { });
                using var host = new RustToDustHamrHost(
                    backend,
                    tempDir,
                    initialHull: "bastion",
                    initialSpawnX: null,
                    initialSpawnZ: null,
                    headlessTelemetry: false);

                Assert.True(host.SetupSession());

                // 1. Default Chase camera capture
                string png1Path = Path.Combine(tempDir, "frame_chase.png");
                string? result1 = host.CaptureFramePng(png1Path);
                Assert.Equal(png1Path, result1);
                Assert.True(File.Exists(png1Path));
                Assert.Equal(fakePng1, File.ReadAllBytes(png1Path));

                // 2. Top-down override -> FreePose capture
                host.SetCamera(yawDeg: 45f, pitchDeg: 10f, mode: "top_down");
                string png2Path = Path.Combine(tempDir, "frame_topdown.png");
                string? result2 = host.CaptureFramePng(png2Path);
                Assert.Equal(png2Path, result2);
                Assert.True(File.Exists(png2Path));
                Assert.Equal(fakePng2, File.ReadAllBytes(png2Path));

                Assert.Equal(2, backend.TotalFramesCaptured);
                Assert.Equal(new[] { RenderCameraKind.Chase, RenderCameraKind.FreePose }, receivedCameraKinds);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            finally
            {
                serverCts.Cancel();
                await serverTask;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
