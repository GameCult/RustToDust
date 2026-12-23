using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Ymir;
using RustToDust.Ymir.Hamr;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// Visionless <see cref="IHamrHostBackend"/> wrapping a headless <see cref="LocalArenaSession"/>
    /// with zero network or GPU dependencies (used for <c>--capture none</c> runs and tests).
    /// </summary>
    public sealed class NullHamrHostBackend : IHamrHostBackend, IDisposable
    {
        private readonly int _seed;
        private readonly ArenaMapKind _mapKind;
        private readonly Action<string>? _logInfo;
        private readonly Action<string>? _logError;
        private LocalArenaSession? _session;
        private float _cameraYaw;
        private float _cameraPitch;
        private bool _disposed;

        public NullHamrHostBackend(
            int seed,
            ArenaMapKind mapKind,
            Action<string>? logInfo = null,
            Action<string>? logError = null)
        {
            _seed = seed;
            _mapKind = mapKind;
            _logInfo = logInfo;
            _logError = logError;
            _session = new LocalArenaSession(_seed, _mapKind, skipInitialDrop: true);
        }

        public NullHamrHostBackend(
            LocalArenaSession session,
            Action<string>? logInfo = null,
            Action<string>? logError = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _seed = session.ViewState.Seed;
            _mapKind = session.ViewState.MapKind;
            _logInfo = logInfo;
            _logError = logError;
        }

        public LocalArenaSession? Session => _session;
        public ArenaMapKind MapKind => _mapKind;
        public float CameraYaw => _cameraYaw;
        public float CameraPitch => _cameraPitch;
        public bool QuitRequested { get; private set; }
        public int ExitCode { get; private set; }

        public Vector3 CurrentCameraPosition
        {
            get
            {
                if (_session is { LocalContender: { } p })
                {
                    return new Vector3(p.X, p.Y + 3f, p.Z);
                }
                return Vector3.Zero;
            }
        }

        public void ApplyCameraState(float yawRad, float pitchRad, bool resetRig)
        {
            _cameraYaw = yawRad;
            _cameraPitch = pitchRad;
        }

        public void ResetSession()
        {
            _session?.Dispose();
            _session = new LocalArenaSession(_seed, _mapKind, skipInitialDrop: true);
        }

        public void SyncPauseState(float pausedRenderAlpha)
        {
        }

        public void FlushRender(float alpha)
        {
        }

        public string? CaptureFramePng(string outPath, in HamrCameraOverride? cameraOverride) => null;

        public void BufferRenderEvents(IReadOnlyList<ISimEvent> events)
        {
        }

        public void RequestQuit(int exitCode)
        {
            QuitRequested = true;
            ExitCode = exitCode;
        }

        public void LogInfo(string msg)
        {
            if (_logInfo is not null)
            {
                _logInfo(msg);
            }
            else
            {
                Console.WriteLine(msg);
            }
        }

        public void LogError(string msg)
        {
            if (_logError is not null)
            {
                _logError(msg);
            }
            else
            {
                Console.Error.WriteLine(msg);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }

    /// <summary>
    /// <see cref="IHamrHostBackend"/> that runs simulation locally in pure .NET via
    /// <see cref="LocalArenaSession"/> and delegates frame rendering over CultNet QUIC to a
    /// shared offscreen Godot <c>RendererDaemon</c> via <see cref="RendererStreamHandle"/>.
    /// </summary>
    public sealed class RendererDaemonHamrBackend : IHamrHostBackend, IDisposable
    {
        private const int MaxBufferedRenderEvents = 4096;

        private readonly int _seed;
        private readonly ArenaMapKind _mapKind;
        private readonly RendererStreamHandle _stream;
        private readonly RenderOutputSpec _outputSpec;
        private readonly RenderOverlayMode _overlayMode;
        private readonly CancellationToken _ct;
        private readonly Action<string>? _logInfo;
        private readonly Action<string>? _logError;
        private readonly List<ISimEvent> _bufferedEvents = new(128);

        private LocalArenaSession? _session;
        private uint _matchGeneration = 1;
        private float _cameraYaw;
        private float _cameraPitch;
        private Vector3 _lastCameraPos;
        private bool _hasLastCameraPos;
        private bool _forceTemporalResetNextFrame = true;
        private bool _disposed;

        public RendererDaemonHamrBackend(
            int seed,
            ArenaMapKind mapKind,
            RendererStreamHandle stream,
            RenderOutputSpec outputSpec,
            RenderOverlayMode overlayMode = RenderOverlayMode.Clean,
            CancellationToken ct = default,
            Action<string>? logInfo = null,
            Action<string>? logError = null)
            : this(
                new LocalArenaSession(seed, mapKind, skipInitialDrop: true),
                stream,
                outputSpec,
                overlayMode,
                ct,
                logInfo,
                logError)
        {
        }

        public RendererDaemonHamrBackend(
            LocalArenaSession session,
            RendererStreamHandle stream,
            RenderOutputSpec outputSpec,
            RenderOverlayMode overlayMode = RenderOverlayMode.Clean,
            CancellationToken ct = default,
            Action<string>? logInfo = null,
            Action<string>? logError = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _outputSpec = outputSpec ?? throw new ArgumentNullException(nameof(outputSpec));
            _overlayMode = overlayMode;
            _ct = ct;
            _logInfo = logInfo;
            _logError = logError;
            _seed = session.ViewState.Seed;
            _mapKind = session.ViewState.MapKind;
        }

        public LocalArenaSession? Session => _session;
        public ArenaMapKind MapKind => _mapKind;
        public float CameraYaw => _cameraYaw;
        public float CameraPitch => _cameraPitch;
        public bool QuitRequested { get; private set; }
        public int ExitCode { get; private set; }
        public int TotalFramesCaptured { get; private set; }
        public float LastRenderMs { get; private set; }
        public float LastEncodeMs { get; private set; }
        public float LastWorldSyncMs { get; private set; }

        public Vector3 CurrentCameraPosition
        {
            get
            {
                if (_hasLastCameraPos)
                {
                    return _lastCameraPos;
                }
                if (_session is { LocalContender: { } p })
                {
                    return new Vector3(p.X, p.Y + 3f, p.Z);
                }
                return Vector3.Zero;
            }
        }

        public void ApplyCameraState(float yawRad, float pitchRad, bool resetRig)
        {
            _cameraYaw = yawRad;
            _cameraPitch = pitchRad;
            if (resetRig)
            {
                _forceTemporalResetNextFrame = true;
            }
        }

        public void ResetSession()
        {
            _bufferedEvents.Clear();
            _session?.Dispose();
            _session = new LocalArenaSession(_seed, _mapKind, skipInitialDrop: true);
            _matchGeneration++;
            _hasLastCameraPos = false;
            _forceTemporalResetNextFrame = true;
        }

        public void SyncPauseState(float pausedRenderAlpha)
        {
        }

        public void FlushRender(float alpha)
        {
        }

        public void BufferRenderEvents(IReadOnlyList<ISimEvent> events)
        {
            if (events is null || events.Count == 0)
            {
                return;
            }

            for (int i = 0; i < events.Count; i++)
            {
                _bufferedEvents.Add(events[i]);
            }

            if (_bufferedEvents.Count > MaxBufferedRenderEvents)
            {
                _bufferedEvents.RemoveRange(0, _bufferedEvents.Count - MaxBufferedRenderEvents);
            }
        }

        public string? CaptureFramePng(string outPath, in HamrCameraOverride? cameraOverride)
        {
            if (_disposed || _session is null || string.IsNullOrWhiteSpace(outPath))
            {
                return null;
            }

            bool forceReset = _forceTemporalResetNextFrame;
            _forceTemporalResetNextFrame = false;

            RenderCameraSpec camSpec;
            if (cameraOverride.HasValue)
            {
                HamrCameraOverride ov = cameraOverride.Value;
                Vector3 lookTarget = ov.Position + ov.LookDirection * 60f;
                _lastCameraPos = ov.Position;
                _hasLastCameraPos = true;
                camSpec = RenderCameraSpec.FreePose(
                    cameraSlot: 0,
                    posX: ov.Position.X,
                    posY: ov.Position.Y,
                    posZ: ov.Position.Z,
                    lookX: lookTarget.X,
                    lookY: lookTarget.Y,
                    lookZ: lookTarget.Z,
                    overlay: _overlayMode,
                    forceTemporalReset: forceReset);
            }
            else
            {
                ContenderState p = _session.LocalContender;
                _lastCameraPos = new Vector3(p.X, p.Y + 3f, p.Z);
                _hasLastCameraPos = true;
                camSpec = RenderCameraSpec.Chase(
                    cameraSlot: 0,
                    contenderId: _session.LocalContenderId,
                    yawRad: _cameraYaw,
                    pitchRad: _cameraPitch,
                    overlay: _overlayMode,
                    forceTemporalReset: forceReset);
            }

            var source = RenderSnapshotSource.FromSession(
                _session,
                matchGeneration: _matchGeneration,
                recentEvents: _bufferedEvents,
                includeGroundDrops: true);

            RenderBatchResponse response;
            try
            {
                response = _stream.RenderBatchAsync(source, new[] { camSpec }, _outputSpec, _ct)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                LogError($"[HamrRenderer] RenderBatchAsync failed for '{outPath}': {ex.Message}");
                return null;
            }
            finally
            {
                _bufferedEvents.Clear();
            }

            if (response.Status != RenderStatus.Ok || response.Frames.Count == 0 || response.Frames[0].Payload.Length == 0)
            {
                LogError($"[HamrRenderer] Render daemon returned status={response.Status} frames={response.Frames.Count} error='{response.Error}'.");
                return null;
            }

            RenderedFrameDto frame = response.Frames[0];
            string fullOutPath = Path.GetFullPath(outPath);
            string? dir = Path.GetDirectoryName(fullOutPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = $"{fullOutPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmpPath, frame.Payload);
                File.Move(tmpPath, fullOutPath, overwrite: true);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                LogError($"[HamrRenderer] Failed atomic PNG write '{fullOutPath}': {ex.Message}");
                return null;
            }

            TotalFramesCaptured++;
            LastRenderMs = frame.RenderMs;
            LastEncodeMs = frame.EncodeMs;
            LastWorldSyncMs = response.WorldSyncMs;
            LogInfo(
                $"[HamrRenderer] Captured '{fullOutPath}' ({frame.Payload.Length} B, " +
                $"sync={response.WorldSyncMs:F1}ms render={frame.RenderMs:F1}ms encode={frame.EncodeMs:F1}ms)");
            return outPath;
        }

        public void RequestQuit(int exitCode)
        {
            QuitRequested = true;
            ExitCode = exitCode;
        }

        public void LogInfo(string msg)
        {
            if (_logInfo is not null)
            {
                _logInfo(msg);
            }
            else
            {
                Console.WriteLine(msg);
            }
        }

        public void LogError(string msg)
        {
            if (_logError is not null)
            {
                _logError(msg);
            }
            else
            {
                Console.Error.WriteLine(msg);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _bufferedEvents.Clear();
            _session?.Dispose();
            _session = null;
        }
    }
}
