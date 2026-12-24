using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Net.Renderer;

namespace RustToDust.Client;

public sealed class RendererDaemonConfig
{
    public IPEndPoint ListenEndPoint { get; init; } = new(IPAddress.Loopback, 4090);
    public string RpkKeyFilePath { get; init; } = "renderer_rpk.seed";
    public List<QuicPeerId> AllowedClientPeers { get; init; } = new();
    public bool AllowAnyClientRpkInsecure { get; init; }
    public ArenaMapKind? PreloadMapKind { get; init; }
    public int MaxStreams { get; init; } = 16;
    public int MaxQueue { get; init; } = 32;
}

/// <summary>
/// Offscreen Vulkan GPU renderer daemon node hosted inside Godot.
/// Serves <see cref="RenderBatchRequest"/> RPCs over CultNet QUIC (<see cref="QuicEndpoint"/>)
/// using a dedicated <see cref="SubViewport"/> (<c>UseTaa = false</c>, volumetric fog temporal
/// reprojection disabled), <see cref="WorldRenderRig"/>, and bounded LRU <see cref="DaemonStreamCache"/>.
/// </summary>
public partial class RendererDaemonHost : Node
{
    private const float TemporalResetTeleportMeters = 20f;
    private const int WarmupFrameCount = 2;

    private sealed class RenderJob
    {
        public RenderBatchRequest Request { get; }
        public TaskCompletionSource<RenderBatchResponse> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RenderJob(RenderBatchRequest request)
        {
            Request = request;
        }
    }

    private readonly RendererDaemonConfig _config;
    private readonly GraphicsSettings _graphicsSettings;
    private readonly GameSettings _gameSettings;
    private readonly InputBindings _inputBindings;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<long, Task> _inflightEncodes = new();
    private readonly CameraDroneRenderSample[] _droneScratch = new CameraDroneRenderSample[CameraDroneSwarm.MaxCapacity];

    private SubViewport _viewport = null!;
    private WorldRenderRig _rig = null!;
    private ThingUiLayer _thingUi = null!;
    private Hud _hud = null!;
    private DaemonStreamCache _streamCache = null!;
    private SionMapData? _preloadedSionMap;
    private Channel<RenderJob> _jobChannel = null!;

    private QuicRuntime? _quicRuntime;
    private QuicRpkIdentity? _quicIdentity;
    private QuicEndpoint? _quicEndpoint;
    private Task? _acceptLoopTask;

    private SnapshotArenaSession? _activeSession;
    private float _activeCameraYaw;
    private int _activePatronDroneId = -1;
    private StreamId _lastRenderedStreamId;
    private int _lastRenderedCameraSlot = int.MinValue;
    private ArenaMapKind _lastRenderedMapKind;
    private bool _hasRenderedAnyFrame;
    private System.Numerics.Vector3 _lastCameraPos;
    private FollowCameraRigState _followCamRigState;

    private int _warmupFramesRemaining;
    private bool _warmupInFlight;
    private bool _listenerStarted;
    private bool _jobInFlight;
    private long _encodeTaskSeq;
    private bool _shuttingDown;

    public RendererDaemonHost(
        RendererDaemonConfig config,
        GraphicsSettings graphicsSettings,
        GameSettings gameSettings,
        InputBindings inputBindings)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _graphicsSettings = graphicsSettings ?? throw new ArgumentNullException(nameof(graphicsSettings));
        _gameSettings = gameSettings ?? throw new ArgumentNullException(nameof(gameSettings));
        _inputBindings = inputBindings ?? throw new ArgumentNullException(nameof(inputBindings));
    }

    public override void _Ready()
    {
        Name = "RendererDaemonHost";

        // Validate server trust policy fail-closed before mounting GPU resources.
        _ = RendererDaemonServerSecurity.BuildServerTrustPolicy(
            _config.ListenEndPoint.Address,
            _config.AllowedClientPeers,
            _config.AllowAnyClientRpkInsecure,
            out _);

        int maxQueue = Math.Clamp(_config.MaxQueue, 1, 256);
        _jobChannel = Channel.CreateBounded<RenderJob>(new BoundedChannelOptions(maxQueue)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        // Preload shared Sion map data if requested so all Sion streams share immutable assets.
        if (_config.PreloadMapKind == ArenaMapKind.Sion)
        {
            _preloadedSionMap = SionMapLoader.Load();
            string? kitsDir = SionCuratedPropCatalog.TryLocateKitsDirectory();
            if (!string.IsNullOrWhiteSpace(kitsDir))
            {
                _ = SionCuratedPropCatalog.LoadOrCreateForSion(_preloadedSionMap, kitsDir);
            }
        }

        _streamCache = new DaemonStreamCache(
            maxStreams: Math.Clamp(_config.MaxStreams, 1, 256),
            sharedSionMapProvider: mapKind => mapKind == ArenaMapKind.Sion ? _preloadedSionMap : null);

        // Offscreen Vulkan SubViewport — TAA disabled (Soul P0 #4) to prevent cross-stream ghosting.
        _viewport = new SubViewport
        {
            Name = "DaemonRenderViewport",
            OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
            UseTaa = false,
            AudioListenerEnable3D = false,
            HandleInputLocally = false,
            GuiDisableInput = true,
            Size = new Vector2I(1280, 720)
        };
        AddChild(_viewport);

        _rig = new WorldRenderRig();
        _rig.Mount(_viewport, _graphicsSettings, preloadVehicles: true);
        DisableVolumetricFogTemporalReprojection();

        _thingUi = new ThingUiLayer { Name = "DaemonThingUiLayer" };
        _viewport.AddChild(_thingUi);

        _hud = new Hud(
            () => _activeSession,
            (_, _) => { },
            () => _activeCameraYaw,
            ProjectWorldToHud,
            _inputBindings,
            () =>
            {
                Vector3 p = _rig.Camera.GlobalPosition;
                return new System.Numerics.Vector3(p.X, p.Y, p.Z);
            },
            () => 1f)
        {
            Name = "DaemonHud",
            Visible = false
        };
        _hud.BindGameSettings(_gameSettings);
        _viewport.AddChild(_hud);
        _hud.BindThingUi(_thingUi);

        // Bind a temporary warm-up session for the preloaded map (or Desert default) so
        // VolumetricCompositorEffect flow texture and sky radiance are warm on the first RPC (Soul P2 #8).
        ArenaMapKind warmupMap = _config.PreloadMapKind ?? ArenaMapKind.Desert;
        using (var warmupSession = new SnapshotArenaSession(
            sharedSionMapProvider: mapKind => mapKind == ArenaMapKind.Sion ? _preloadedSionMap : null,
            initialSeed: 42,
            initialMapKind: warmupMap))
        {
            _rig.Camera.GlobalPosition = new Vector3(0f, 35f, -45f);
            _rig.Camera.LookAt(Vector3.Zero, Vector3.Up);
            _rig.BindSession(warmupSession, elapsedSeconds: 0f, inLobby: false, flushTilesSync: true);
            DisableVolumetricFogTemporalReprojection();
            _rig.ResetTemporalHistory();
            _lastRenderedMapKind = warmupMap;
        }

        _warmupFramesRemaining = WarmupFrameCount;
    }

    public override void _Process(double delta)
    {
        if (_shuttingDown)
        {
            return;
        }

        if (!_listenerStarted)
        {
            if (_warmupInFlight)
            {
                return;
            }

            if (_warmupFramesRemaining > 0)
            {
                _ = RunWarmupFrameAsync();
                return;
            }

            StartQuicListener();
            return;
        }

        if (_jobInFlight)
        {
            return;
        }

        if (_jobChannel.Reader.TryRead(out RenderJob? job))
        {
            _ = ProcessRenderJobAsync(job);
        }
    }

    private async Task RunWarmupFrameAsync()
    {
        _warmupInFlight = true;
        try
        {
            _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            await WaitForFramePostDrawAsync(_shutdownCts.Token);
            _warmupFramesRemaining--;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[RendererDaemon] Warm-up frame failed: {ex.Message}");
            _warmupFramesRemaining = 0;
        }
        finally
        {
            _warmupInFlight = false;
        }
    }

    private void StartQuicListener()
    {
        _listenerStarted = true;
        try
        {
            QuicTrustPolicy trustPolicy = RendererDaemonServerSecurity.BuildServerTrustPolicy(
                _config.ListenEndPoint.Address,
                _config.AllowedClientPeers,
                _config.AllowAnyClientRpkInsecure,
                out bool isLoopbackOpenDevMode);

            byte[] seed = ServerRpkKeyStore.LoadOrCreateSeed(_config.RpkKeyFilePath);
            _quicIdentity = QuicRpkIdentity.FromSeed(seed);
            _quicRuntime = new QuicRuntime();
            _quicEndpoint = QuicEndpoint.BindServer(_quicRuntime, _config.ListenEndPoint, _quicIdentity, trustPolicy);

            IPEndPoint boundEp = _quicEndpoint.LocalEndPoint;
            string peerHex = _quicEndpoint.LocalPeerId.ToHex();
            string hostStr = boundEp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? $"[{boundEp.Address}]"
                : boundEp.Address.ToString();

            if (isLoopbackOpenDevMode)
            {
                GD.Print($"[RendererDaemon] Loopback dev mode: accepting local RPK clients on {hostStr}:{boundEp.Port}.");
            }

            string banner = $"RendererDaemon listening on {hostStr}:{boundEp.Port} PeerId={peerHex} ConnectUri={hostStr}:{boundEp.Port}@{peerHex}";
            Console.Out.WriteLine(banner);
            Console.Out.Flush();

            _acceptLoopTask = Task.Run(() => AcceptConnectionsLoopAsync(_shutdownCts.Token));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[RendererDaemon] Failed to start CultNet QUIC listener: {ex.Message}");
            Console.Error.WriteLine($"RendererDaemon startup failed: {ex.Message}");
            Console.Error.Flush();
            GetTree().Quit(1);
        }
    }

    private async Task AcceptConnectionsLoopAsync(CancellationToken ct)
    {
        if (_quicEndpoint is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            QuicConnection? conn;
            try
            {
                conn = await _quicEndpoint.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    GD.PrintErr($"[RendererDaemon] AcceptAsync error: {ex.Message}");
                }
                continue;
            }

            if (conn is null)
            {
                break;
            }

            _ = Task.Run(() => HandleConnectionAsync(conn, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(QuicConnection conn, CancellationToken ct)
    {
        using (conn)
        {
            while (!ct.IsCancellationRequested && !conn.IsClosed)
            {
                QuicStream? stream;
                try
                {
                    stream = await conn.AcceptStreamAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }

                if (stream is null)
                {
                    break;
                }

                _ = Task.Run(() => HandleRpcStreamAsync(stream, ct), ct);
            }
        }
    }

    private async Task HandleRpcStreamAsync(QuicStream stream, CancellationToken ct)
    {
        using (stream)
        {
            uint msgSeq = 0;
            RenderBatchResponse response;
            try
            {
                var incoming = await RenderStreamFraming.ReadMessageAsync(stream, ct).ConfigureAwait(false);
                if (!incoming.HasValue)
                {
                    return;
                }

                msgSeq = incoming.Value.MsgSeq;
                RenderBatchRequest request = RendererDaemonCodec.DeserializeRequest(incoming.Value.Payload);

                if (!request.TryValidate(out string? validationError))
                {
                    response = new RenderBatchResponse
                    {
                        Status = RenderStatus.InvalidRequest,
                        Error = validationError
                    };
                }
                else
                {
                    var job = new RenderJob(request);
                    if (!_jobChannel.Writer.TryWrite(job))
                    {
                        response = new RenderBatchResponse
                        {
                            Status = RenderStatus.BusyTimeout,
                            Error = $"Renderer queue full (max {_config.MaxQueue})."
                        };
                    }
                    else
                    {
                        response = await job.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                response = new RenderBatchResponse
                {
                    Status = ex is InvalidDataException ? RenderStatus.InvalidRequest : RenderStatus.InternalError,
                    Error = ex.Message
                };
            }

            try
            {
                byte[] respBytes = RendererDaemonCodec.SerializeResponse(response);
                await RenderStreamFraming.WriteMessageAsync(stream, msgSeq, respBytes, fin: true, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"[RendererDaemon] Failed to write RPC response (msgSeq={msgSeq}, status={response.Status}): {ex.Message}");
            }
        }
    }

    private async Task ProcessRenderJobAsync(RenderJob job)
    {
        _jobInFlight = true;
        try
        {
            RenderBatchRequest req = job.Request;
            var streamId = new StreamId(req.StreamId);

            var syncSw = Stopwatch.StartNew();
            bool applied = _streamCache.TryApplySnapshot(
                streamId,
                req.Snapshot,
                out SnapshotArenaSession? session,
                out bool appliedKeyframe);

            if (!applied || session is null)
            {
                job.Completion.TrySetResult(new RenderBatchResponse
                {
                    Status = RenderStatus.NeedKeyframe,
                    Error = "Stream not cached or delta out-of-sync; resend Keyframe."
                });
                return;
            }

            _activeSession = session;
            MatchState state = session.ViewState;

            var targetSize = new Vector2I(req.Output.Width, req.Output.Height);
            bool anyHudOverlay = false;
            for (int i = 0; i < req.Cameras.Count; i++)
            {
                if (req.Cameras[i].Overlay == RenderOverlayMode.PlayerHud)
                {
                    anyHudOverlay = true;
                    break;
                }
            }
            // Offline/daemon single-frame captures lack TAA accumulation: render at 2x SSAA.
            // Without HUD overlay, render SubViewport at 2x (clamped <= 4096) and Lanczos-downsample on the encode worker;
            // with PlayerHud overlay, keep SubViewport at 1x so HUD layout stays native while 3D renders at Scaling3DScale=2.0.
            bool canSupersampleViewport = !anyHudOverlay && targetSize.X * 2 <= 4096 && targetSize.Y * 2 <= 4096;
            Vector2I desiredViewportSize = canSupersampleViewport
                ? new Vector2I(targetSize.X * 2, targetSize.Y * 2)
                : targetSize;
            float desiredScaling3D = canSupersampleViewport ? 1.0f : 2.0f;
            if (_viewport.Size != desiredViewportSize)
            {
                _viewport.Size = desiredViewportSize;
            }
            if (_viewport.Scaling3DMode != Viewport.Scaling3DModeEnum.Bilinear)
            {
                _viewport.Scaling3DMode = Viewport.Scaling3DModeEnum.Bilinear;
            }
            if (MathF.Abs(_viewport.Scaling3DScale - desiredScaling3D) > 0.001f)
            {
                _viewport.Scaling3DScale = desiredScaling3D;
            }

            bool streamChanged = !_hasRenderedAnyFrame || _lastRenderedStreamId != streamId;
            bool mapChanged = !_hasRenderedAnyFrame || _lastRenderedMapKind != state.MapKind;

            if (streamChanged || appliedKeyframe || mapChanged)
            {
                _rig.BindSession(session, state.Time, inLobby: false, flushTilesSync: true);
                DisableVolumetricFogTemporalReprojection();
                _rig.ResetTemporalHistory();
                _followCamRigState.Reset(Mathf.DegToRad(5f), initialPodBlend: 0f);
                _lastRenderedMapKind = state.MapKind;
            }
            else if (!_rig.Atmosphere.MatchesVisualWeather(state.Weather))
            {
                _rig.Atmosphere.SnapWeather(state.Weather);
            }

            syncSw.Stop();
            float worldSyncMs = (float)syncSw.Elapsed.TotalMilliseconds;

            var encodeTasks = new List<Task<RenderedFrameDto>>(req.Cameras.Count);

            for (int i = 0; i < req.Cameras.Count; i++)
            {
                RenderCameraSpec camSpec = req.Cameras[i];
                var camRenderSw = Stopwatch.StartNew();

                System.Numerics.Vector3 camPos = ApplyCameraPose(session, camSpec);
                float teleportDist = _hasRenderedAnyFrame
                    ? System.Numerics.Vector3.Distance(_lastCameraPos, camPos)
                    : float.PositiveInfinity;

                if (streamChanged ||
                    camSpec.ForceTemporalReset ||
                    camSpec.CameraSlot != _lastRenderedCameraSlot ||
                    teleportDist > TemporalResetTeleportMeters)
                {
                    _rig.ResetTemporalHistory();
                }

                _hud.Visible = camSpec.Overlay == RenderOverlayMode.PlayerHud;
                _rig.SyncFrame(session, state.Time, dt: 0f, alpha: 1f, flushTilesSync: true, excludedDroneId: _activePatronDroneId);
                DisableVolumetricFogTemporalReprojection();

                _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
                await WaitForFramePostDrawAsync(_shutdownCts.Token);

                Image img = _viewport.GetTexture().GetImage();
                camRenderSw.Stop();
                float renderMs = (float)camRenderSw.Elapsed.TotalMilliseconds;

                _lastRenderedStreamId = streamId;
                _lastRenderedCameraSlot = camSpec.CameraSlot;
                _lastCameraPos = camPos;
                _hasRenderedAnyFrame = true;
                streamChanged = false;

                int width = req.Output.Width;
                int height = req.Output.Height;
                RenderOutputFormat format = req.Output.Format;
                int jpegQuality = req.Output.JpegQuality;
                int cameraSlot = camSpec.CameraSlot;

                encodeTasks.Add(StartTrackedEncode(img, cameraSlot, width, height, format, jpegQuality, renderMs));
            }

            _hud.Visible = false;

            RenderedFrameDto[] frames = await Task.WhenAll(encodeTasks);
            job.Completion.TrySetResult(new RenderBatchResponse
            {
                Status = RenderStatus.Ok,
                Frames = new List<RenderedFrameDto>(frames),
                WorldSyncMs = worldSyncMs
            });
        }
        catch (OperationCanceledException)
        {
            job.Completion.TrySetResult(new RenderBatchResponse
            {
                Status = RenderStatus.InternalError,
                Error = "Renderer daemon shutting down."
            });
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[RendererDaemon] Render job failed: {ex}");
            job.Completion.TrySetResult(new RenderBatchResponse
            {
                Status = RenderStatus.InternalError,
                Error = ex.Message
            });
        }
        finally
        {
            _jobInFlight = false;
        }
    }

    private Task<RenderedFrameDto> StartTrackedEncode(
        Image img,
        int cameraSlot,
        int width,
        int height,
        RenderOutputFormat format,
        int jpegQuality,
        float renderMs)
    {
        long taskId = Interlocked.Increment(ref _encodeTaskSeq);
        Task<RenderedFrameDto> task = Task.Run(() =>
        {
            var encSw = Stopwatch.StartNew();
            using (img)
            {
                if (width > 0 && height > 0 && (img.GetWidth() != width || img.GetHeight() != height))
                {
                    img.Resize(width, height, Image.Interpolation.Lanczos);
                }
                byte[] payload = format switch
                {
                    RenderOutputFormat.Png => img.SavePngToBuffer(),
                    RenderOutputFormat.Jpeg => img.SaveJpgToBuffer(Math.Clamp(jpegQuality, 1, 100) / 100f),
                    RenderOutputFormat.RawRgb24 => ExtractRgb24(img),
                    _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported RenderOutputFormat.")
                };
                encSw.Stop();
                return new RenderedFrameDto
                {
                    CameraSlot = cameraSlot,
                    Width = img.GetWidth() > 0 ? img.GetWidth() : width,
                    Height = img.GetHeight() > 0 ? img.GetHeight() : height,
                    Format = format,
                    Payload = payload,
                    RenderMs = renderMs,
                    EncodeMs = (float)encSw.Elapsed.TotalMilliseconds
                };
            }
        });

        _inflightEncodes[taskId] = task;
        _ = task.ContinueWith(
            _ => _inflightEncodes.TryRemove(taskId, out Task? _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private static byte[] ExtractRgb24(Image img)
    {
        if (img.GetFormat() != Image.Format.Rgb8)
        {
            img.Convert(Image.Format.Rgb8);
        }
        return img.GetData();
    }

    private System.Numerics.Vector3 ApplyCameraPose(SnapshotArenaSession session, RenderCameraSpec spec)
    {
        _activePatronDroneId = -1;
        MatchState state = session.ViewState;
        Camera3D cam = _rig.Camera;
        cam.Fov = Math.Clamp(spec.FovDeg, RenderCameraSpec.MinFovDeg, RenderCameraSpec.MaxFovDeg);
        cam.Near = ClientCameraRigMath.NearPlane;
        cam.Far = ClientCameraRigMath.FarPlane;

        if (spec.Kind == RenderCameraKind.FreePose)
        {
            var pos = new Vector3(spec.PosX, spec.PosY, spec.PosZ);
            var look = new Vector3(spec.LookX, spec.LookY, spec.LookZ);
            if (pos.DistanceSquaredTo(look) < 1e-4f)
            {
                look = pos + new Vector3(0f, 0f, -10f);
            }
            Vector3 fwd = (look - pos).Normalized();
            Vector3 up = Mathf.Abs(fwd.Dot(Vector3.Up)) > 0.999f ? Vector3.Forward : Vector3.Up;
            cam.GlobalPosition = pos;
            cam.LookAt(look, up);
            _activeCameraYaw = MathF.Atan2(fwd.X, fwd.Z);
            return new System.Numerics.Vector3(pos.X, pos.Y, pos.Z);
        }

        if (spec.Kind == RenderCameraKind.PatronDrone)
        {
            int count = session.SampleInterpolatedCameraDrones(1f, _droneScratch);
            CameraDroneRenderSample? matched = null;
            for (int i = 0; i < count; i++)
            {
                if (_droneScratch[i].DroneId == spec.DroneId)
                {
                    matched = _droneScratch[i];
                    break;
                }
            }
            if (!matched.HasValue && count > 0)
            {
                matched = _droneScratch[Math.Clamp(spec.DroneId, 0, count - 1)];
            }

            if (matched.HasValue)
            {
                CameraDroneRenderSample d = matched.Value;
                _activePatronDroneId = d.DroneId;
                var pos = new Vector3(d.Pos.X, d.Pos.Y, d.Pos.Z);
                float cp = MathF.Cos(d.Pitch);
                var fwd = new Vector3(MathF.Sin(d.Yaw) * cp, -MathF.Sin(d.Pitch), MathF.Cos(d.Yaw) * cp).Normalized();
                Vector3 up = Mathf.Abs(fwd.Dot(Vector3.Up)) > 0.999f ? Vector3.Forward : Vector3.Up;
                cam.GlobalPosition = pos;
                cam.LookAt(pos + fwd * 25f, up);
                _activeCameraYaw = d.Yaw;
                return d.Pos;
            }
        }

        // Chase camera (or fallback if PatronDrone list is empty)
        int contenderIdx = Math.Clamp(spec.ContenderId, 0, Math.Max(0, state.Contenders.Count - 1));
        ContenderState contender = state.Contenders[contenderIdx];
        var (posInterp, _, _) = session.GetInterpolatedContenderPose(contenderIdx, 1f);
        ChassisSpec chassis = contender.Grid.Spec;

        float yawRad = spec.YawRad ?? contender.Yaw;
        float pitchRad = spec.PitchRad ?? Mathf.DegToRad(5f);
        float zoom = Math.Clamp(spec.Zoom, RenderCameraSpec.MinZoom, RenderCameraSpec.MaxZoom);
        _activeCameraYaw = yawRad;

        var rigInput = new FollowCameraInput(
            ContenderPos: posInterp,
            IsInDropPod: contender.IsInDropPod,
            ChassisId: chassis.Id,
            HalfWidth: chassis.HalfWidth,
            HalfHeight: chassis.HalfHeight,
            HalfLength: chassis.HalfLength,
            CameraYawRad: yawRad,
            CameraZoom: zoom,
            TargetActivePitchRad: pitchRad,
            FovDeg: cam.Fov,
            Dt: 1f,
            GearTopOffsetY: 0f,
            IsVtol: chassis.IsVtol,
            IsWalker: chassis.IsWalker);

        _followCamRigState.CameraPitchRad = pitchRad;
        CameraPose rigPose = ClientCameraRigMath.ComputeFollowCameraPose(
            in rigInput,
            ref _followCamRigState,
            castStaticRay: (orig, dir, maxDist) =>
            {
                ClientRayHit hit = session.CastStaticWorldRayClosest(orig, dir * maxDist);
                return (hit.Hit, hit.Fraction * maxDist);
            },
            sampleTerrainHeight: (x, z) => state.Terrain.SampleHeight(x, z));

        var godotPos = new Vector3(rigPose.Position.X, rigPose.Position.Y, rigPose.Position.Z);
        var godotTarget = new Vector3(rigPose.Target.X, rigPose.Target.Y, rigPose.Target.Z);
        if (godotPos.DistanceSquaredTo(godotTarget) < 1e-4f)
        {
            godotTarget = godotPos + new Vector3(0f, 0f, -10f);
        }
        cam.GlobalPosition = godotPos;
        cam.LookAt(godotTarget, Vector3.Up);
        return rigPose.Position;
    }

    private void DisableVolumetricFogTemporalReprojection()
    {
        if (_rig?.Atmosphere?.Environment is not null)
        {
            _rig.Atmosphere.Environment.VolumetricFogTemporalReprojectionEnabled = false;
        }
    }

    private Task WaitForFramePostDrawAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.None);
        CancellationTokenRegistration reg = default;

        void OnPostDraw()
        {
            RenderingServer.FramePostDraw -= OnPostDraw;
            reg.Dispose();
            tcs.TrySetResult();
        }

        RenderingServer.FramePostDraw += OnPostDraw;
        if (ct.CanBeCanceled)
        {
            reg = ct.Register(() =>
            {
                RenderingServer.FramePostDraw -= OnPostDraw;
                tcs.TrySetCanceled(ct);
            });
        }

        return tcs.Task;
    }

    private (bool Valid, bool InFront, Vector2 ScreenPos, System.Numerics.Vector3 CamLocal) ProjectWorldToHud(System.Numerics.Vector3 worldPos)
    {
        Camera3D cam = _rig.Camera;
        if (cam is null || !GodotObject.IsInstanceValid(cam) || !cam.IsInsideTree())
        {
            return (false, false, Vector2.Zero, System.Numerics.Vector3.Zero);
        }

        var wp = new Vector3(worldPos.X, worldPos.Y, worldPos.Z);
        Transform3D camXform = cam.GlobalTransform;
        Vector3 rel = wp - camXform.Origin;
        Basis b = camXform.Basis;
        float localRight = rel.Dot(b.X);
        float localUp = rel.Dot(b.Y);
        float localForward = -rel.Dot(b.Z);
        var camLocal = new System.Numerics.Vector3(localRight, localUp, localForward);
        if (localForward <= 0.1f)
        {
            return (true, false, Vector2.Zero, camLocal);
        }

        Vector2 sp = cam.UnprojectPosition(wp);
        if (!float.IsFinite(sp.X) || !float.IsFinite(sp.Y))
        {
            return (true, false, Vector2.Zero, camLocal);
        }
        return (true, true, sp, camLocal);
    }

    public override void _ExitTree()
    {
        _shuttingDown = true;
        _shutdownCts.Cancel();
        _jobChannel?.Writer.TryComplete();

        try { _quicEndpoint?.Dispose(); } catch { }
        try { _quicRuntime?.Dispose(); } catch { }
        try { _quicIdentity?.Dispose(); } catch { }

        // Soul P0 #4: synchronously drain all in-flight off-thread Image encodes BEFORE
        // Godot tears down native Image packers on exit.
        Task[] pending = new List<Task>(_inflightEncodes.Values).ToArray();
        if (pending.Length > 0)
        {
            try
            {
                Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Individual encode failures are already observed by job completion.
            }
        }

        _streamCache?.Dispose();
        _shutdownCts.Dispose();
    }
}
