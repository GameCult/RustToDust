using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Shared Godot <see cref="CanvasLayer"/> owning the single <see cref="ThingHostSession"/>,
/// overlay <see cref="HbGpuCanvas"/>, input/focus/clipboard bridge, and command dispatch for all
/// Thing 2 UI surfaces (<c>Layer = 20</c>).
/// </summary>
public sealed partial class ThingUiLayer : CanvasLayer
{
    public const string DefaultProviderId = "rtd.ui";

    private enum PendingSurfaceOp
    {
        None,
        Show,
        Clear
    }

    private sealed class SurfaceRegistration
    {
        public required SurfaceDocument Document { get; init; }
        public required string ProviderId { get; init; }
        public required string SurfaceKey { get; init; }
        public required Func<CommandInvocation, CommandResult> CommandHandler { get; init; }
        public Action<string, string>? TextInputBlurred { get; init; }
        public Action<string, string, Rect2, HbGpuCanvas, uint, uint>? EmbedHandler { get; init; }
        public Func<InputEvent, bool>? EmbedPointerInputHandler { get; init; }
    }

    private sealed partial class ThingInputControl : Control
    {
        private readonly ThingUiLayer _owner;

        public ThingInputControl(ThingUiLayer owner)
        {
            _owner = owner;
            Name = "ThingInputControl";
            FocusMode = FocusModeEnum.All;
            MouseFilter = MouseFilterEnum.Ignore;
            Visible = false;
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (_owner.HandleModalGuiInput(@event))
            {
                AcceptEvent();
            }
        }

        public override void _Notification(int what)
        {
            if (what == NotificationFocusEnter)
            {
                _owner.OnControlFocusChanged(true);
            }
            else if (what == NotificationFocusExit)
            {
                _owner.OnControlFocusChanged(false);
            }
            else if (what == NotificationMouseExit)
            {
                _owner.OnPointerExit();
            }
        }
    }

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ThingHbGpuRenderer _renderer = new();
    private readonly Dictionary<string, SurfaceRegistration> _surfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rect2> _panelBoundsCache = new(StringComparer.Ordinal);

    private ThingHostSession? _host;
    private HbGpuCanvas _canvas = null!;
    private ThingInputControl _inputControl = null!;
    private ThingFrameResult _lastFrame = ThingFrameResult.Empty;

    private string? _activeProviderId;
    private string? _activeSurfaceKey;
    private bool _activeIsModal = true;
    private bool _dirty = true;

    // Re-entrancy deferral: surface transitions requested inside CommandHandler wait until
    // CommandResult is admitted and drained by _host.Frame(...) so Thing never emits UnknownInvocation.
    private bool _inCommandDispatch;
    private PendingSurfaceOp _pendingOp;
    private string? _pendingProviderId;
    private string? _pendingSurfaceKey;
    private bool _pendingIsModal = true;
    private bool _pendingDraftReset;
    private bool _pendingClearFocus;

    private bool _wasImeActive;
    private string _lastImeNode = string.Empty;
    private string _lastImeText = string.Empty;
    private string _lastLoggedDiagSignature = string.Empty;
    private uint _lastCursorShape = ThingNative.CursorDefault;
    private int _pointerButtonsDown;
    private bool _nonModalPointerCaptured;
    private bool _embedPointerCaptured;
    private Vector2 _lastViewport = new(1280f, 720f);
    private float _lastScale = 1f;
    private bool _disposed;

    public ThingUiLayer()
    {
        Layer = 20;
        Visible = false;
    }

    /// <summary>
    /// Logical active surface key (immediately reflects deferred Show/Clear while inside a command callback).
    /// </summary>
    public string? ActiveSurfaceKey => _pendingOp switch
    {
        PendingSurfaceOp.Show => _pendingSurfaceKey,
        PendingSurfaceOp.Clear => null,
        _ => _activeSurfaceKey
    };

    public bool IsActiveModal => _pendingOp switch
    {
        PendingSurfaceOp.Show => _pendingIsModal,
        PendingSurfaceOp.Clear => false,
        _ => _activeSurfaceKey is not null && _activeIsModal
    };

    public bool WantsPointer => ActiveSurfaceKey is not null && _lastFrame.WantsPointer;
    public bool WantsKeyboard => ActiveSurfaceKey is not null && _lastFrame.WantsKeyboard;
    public bool IsTextInputFocused => ActiveSurfaceKey is not null && _lastFrame.Ime.Active;
    public string? FocusedInputNodeId => IsTextInputFocused ? _lastFrame.Ime.Node : null;
    public string LiveImeText => IsTextInputFocused ? _lastFrame.Ime.Text : string.Empty;
    public HbGpuCanvas OverlayCanvas => _canvas;
    public ThingFrameResult LastFrame => _lastFrame;
    public ThingDecodedDiagnostic[] LastFrameDiagnostics => _lastFrame.Diagnostics;
    public int LastFrameDiagnosticsCount => _lastFrame.Diagnostics.Length;

    public bool IsSurfaceActive(string surfaceKey) =>
        string.Equals(ActiveSurfaceKey, surfaceKey, StringComparison.Ordinal);

    public bool IsSurfaceTextInputFocused(string surfaceKey) =>
        IsSurfaceActive(surfaceKey) && _lastFrame.Ime.Active;

    public override void _Ready()
    {
        _canvas = new HbGpuCanvas
        {
            Name = "ThingHbGpuCanvas",
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_canvas);

        _inputControl = new ThingInputControl(this);
        _inputControl.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_inputControl);

        EnsureHostInitialized();
    }

    public void EnsureHostInitialized()
    {
        if (_host is not null || _disposed)
        {
            return;
        }

        _host = new ThingHostSession("rtd.client", invocationTimeoutMs: 15_000u);
        string fontPath = HbGpuCanvas.ResolveKryptonPath();
        byte[] fontBytes = File.ReadAllBytes(fontPath);

        uint regularId = _host.RegisterFont(fontBytes, 450f, 100f, 0f);
        uint mediumId = _host.RegisterFont(fontBytes, 600f, 100f, 0f);
        uint boldId = _host.RegisterFont(fontBytes, 700f, 100f, 0f);

        _renderer.RegisterFontAxes(regularId, 450f, 100f, 0f);
        _renderer.RegisterFontAxes(mediumId, 600f, 100f, 0f);
        _renderer.RegisterFontAxes(boldId, 700f, 100f, 0f);

        ImperialThingPalette.ApplyImperialTheme(_host, regularId, mediumId, boldId);
    }

    public void RegisterSchema(string schemaId, params string[] memberNames)
    {
        EnsureHostInitialized();
        _host!.RegisterSchema(schemaId, memberNames);
    }

    public void RegisterSurface(
        SurfaceDocument doc,
        Func<CommandInvocation, CommandResult> handler,
        Action<string, string>? onTextInputBlurred = null,
        Action<string, string, Rect2, HbGpuCanvas, uint, uint>? onEmbed = null,
        Func<InputEvent, bool>? onEmbedPointerInput = null)
    {
        EnsureHostInitialized();
        _surfaces[doc.RecordKey] = new SurfaceRegistration
        {
            Document = doc,
            ProviderId = doc.ProviderId,
            SurfaceKey = doc.RecordKey,
            CommandHandler = handler,
            TextInputBlurred = onTextInputBlurred,
            EmbedHandler = onEmbed,
            EmbedPointerInputHandler = onEmbedPointerInput
        };
        _host!.AdmitSurface(doc);
        _dirty = true;
    }

    public void AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray)
    {
        EnsureHostInitialized();
        _host!.AdmitStateArray(providerId, schemaId, key, writeArray);
        _dirty = true;
    }

    public void PurgeRecords(string providerId, string schemaId)
    {
        EnsureHostInitialized();
        _host!.PurgeRecords(providerId, schemaId);
        _dirty = true;
    }

    public void MarkDirty()
    {
        _dirty = true;
    }

    public bool TryGetLastEmbedRect(string slotKind, string slotId, out Rect2 rect)
    {
        ThingCmd[] cmds = _lastFrame.Commands;
        for (int i = 0; i < cmds.Length; i++)
        {
            ref readonly ThingCmd c = ref cmds[i];
            if (c.Kind == ThingNative.CmdEmbed)
            {
                string kind = _lastFrame.ReadSpanUtf8(c.Off1, c.Len1);
                string id = _lastFrame.ReadSpanUtf8(c.Off2, c.Len2);
                if (string.Equals(kind, slotKind, StringComparison.Ordinal) &&
                    string.Equals(id, slotId, StringComparison.Ordinal))
                {
                    rect = new Rect2(c.X, c.Y, c.W, c.H);
                    return true;
                }
            }
        }
        rect = default;
        return false;
    }

    public void ShowSurface(string providerId, string surfaceKey, bool isModal = true)
    {
        EnsureHostInitialized();
        if (_inCommandDispatch)
        {
            _pendingOp = PendingSurfaceOp.Show;
            _pendingProviderId = providerId;
            _pendingSurfaceKey = surfaceKey;
            _pendingIsModal = isModal;
            return;
        }

        ExecuteShowSurface(providerId, surfaceKey, isModal);
    }

    public void ClearSurface(string surfaceKey)
    {
        if (_inCommandDispatch)
        {
            if (string.Equals(ActiveSurfaceKey, surfaceKey, StringComparison.Ordinal))
            {
                _pendingOp = PendingSurfaceOp.Clear;
                _pendingProviderId = null;
                _pendingSurfaceKey = surfaceKey;
                _pendingIsModal = false;
            }
            return;
        }

        ExecuteClearSurface(surfaceKey);
    }

    /// <summary>
    /// Purges uncommitted <c>Core.drafts</c> on the active surface so rendered <c>TextInput</c> controls
    /// immediately reflect newly admitted sanitized state (e.g., 24-char callsign clamp on blur).
    /// Defers cleanly if called mid-command or while a pointer button press is in progress.
    /// </summary>
    public void ResetActiveSurfaceDrafts()
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }

        if (_inCommandDispatch || _pointerButtonsDown > 0)
        {
            _pendingDraftReset = true;
            return;
        }

        ExecuteResetActiveSurfaceDrafts();
    }

    private void ExecuteShowSurface(string providerId, string surfaceKey, bool isModal)
    {
        if (string.Equals(_activeSurfaceKey, surfaceKey, StringComparison.Ordinal) &&
            string.Equals(_activeProviderId, providerId, StringComparison.Ordinal) &&
            _activeIsModal == isModal)
        {
            _dirty = true;
            return;
        }

        if (_activeSurfaceKey is not null)
        {
            ExecuteClearSurface(_activeSurfaceKey);
        }

        _activeProviderId = providerId;
        _activeSurfaceKey = surfaceKey;
        _activeIsModal = isModal;
        _nonModalPointerCaptured = false;
        _embedPointerCaptured = false;
        _pointerButtonsDown = 0;

        _host!.ShowSurface(providerId, surfaceKey);
        _host.PushFocus(true);

        Visible = true;
        if (_inputControl is not null)
        {
            _inputControl.Visible = isModal;
            _inputControl.MouseFilter = isModal ? Control.MouseFilterEnum.Stop : Control.MouseFilterEnum.Ignore;
            if (isModal && IsInsideTree())
            {
                _inputControl.GrabFocus();
            }
            else if (!isModal)
            {
                _inputControl.ReleaseFocus();
            }
        }

        _dirty = true;
        PumpNow();
    }

    private void ExecuteClearSurface(string surfaceKey)
    {
        if (_activeSurfaceKey is null || !string.Equals(_activeSurfaceKey, surfaceKey, StringComparison.Ordinal))
        {
            return;
        }

        string outgoingKey = _activeSurfaceKey;
        FlushActiveTextInputBlur();

        _activeProviderId = null;
        _activeSurfaceKey = null;
        _activeIsModal = false;
        _pendingDraftReset = false;
        _pendingClearFocus = false;
        _nonModalPointerCaptured = false;
        _embedPointerCaptured = false;
        _pointerButtonsDown = 0;
        _wasImeActive = false;
        _lastImeNode = string.Empty;
        _lastImeText = string.Empty;
        _lastLoggedDiagSignature = string.Empty;
        _lastFrame = ThingFrameResult.Empty;

        if (_host is not null && !_host.IsDisposed)
        {
            GetViewportMetrics(out float vpW, out float vpH, out float scale);
            if (_surfaces.TryGetValue(outgoingKey, out var reg))
            {
                // Purge Core.drafts + pump Core::switch() to shown=None + keep SurfaceDocument admitted for next show.
                _host.ClearSurfaceAndPurgeDrafts(reg.Document, _clock.ElapsedMilliseconds, vpW, vpH, scale, reshow: false);
            }
            else
            {
                _host.ClearSurface();
                _host.Frame(_clock.ElapsedMilliseconds, vpW, vpH, scale);
            }
        }

        Visible = false;
        if (_inputControl is not null)
        {
            _inputControl.ReleaseFocus();
            _inputControl.Visible = false;
            _inputControl.MouseFilter = Control.MouseFilterEnum.Ignore;
            _inputControl.MouseDefaultCursorShape = Control.CursorShape.Arrow;
        }
        ResetCursorShape();

        if (_canvas is not null && IsInsideTree())
        {
            _canvas.BeginFrame();
            _canvas.EndFrameAndSubmit();
        }
    }

    private void ExecuteResetActiveSurfaceDrafts()
    {
        _pendingDraftReset = false;
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }
        if (!_surfaces.TryGetValue(_activeSurfaceKey, out var reg))
        {
            return;
        }

        GetViewportMetrics(out float vpW, out float vpH, out float scale);
        _lastViewport = new Vector2(vpW, vpH);
        _lastScale = scale;

        ThingFrameResult frame = _host.ClearSurfaceAndPurgeDrafts(
            reg.Document,
            _clock.ElapsedMilliseconds,
            vpW,
            vpH,
            scale,
            reshow: true);

        _lastFrame = frame;
        _wasImeActive = frame.Ime.Active;
        _lastImeNode = frame.Ime.Active ? frame.Ime.Node : string.Empty;
        _lastImeText = frame.Ime.Active ? frame.Ime.Text : string.Empty;
        UpdatePanelBoundsCache(reg.SurfaceKey, frame);
        LogFrameDiagnostics(reg.SurfaceKey, frame);
        SyncCursorShape(frame.CursorShape);

        if (_canvas is not null && IsInsideTree())
        {
            _renderer.Render(frame, _canvas, vpW, vpH, reg.EmbedHandler);
        }
    }

    public void ClearFocus()
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }
        if (_inCommandDispatch)
        {
            _pendingClearFocus = true;
            return;
        }
        ExecuteClearFocus();
    }

    private void ExecuteClearFocus()
    {
        _pendingClearFocus = false;
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }
        FlushActiveTextInputBlur();
        _host.ClearFocus();
        _dirty = true;
        PumpNow();
    }

    public Rect2 GetPanelBoundsHint(string surfaceKey, Rect2 fallback = default)
    {
        if (_panelBoundsCache.TryGetValue(surfaceKey, out Rect2 cached) && cached.Size.X > 1f && cached.Size.Y > 1f)
        {
            return cached;
        }
        return fallback;
    }

    public void PumpNow()
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null || _inCommandDispatch)
        {
            return;
        }

        GetViewportMetrics(out float vpW, out float vpH, out float scale);
        _lastViewport = new Vector2(vpW, vpH);
        _lastScale = scale;
        RunHostFrameAndRender(vpW, vpH, scale);
    }

    public override void _Process(double delta)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }

        GetViewportMetrics(out float vpW, out float vpH, out float scale);
        bool sizeChanged = MathF.Abs(vpW - _lastViewport.X) > 0.5f
            || MathF.Abs(vpH - _lastViewport.Y) > 0.5f
            || MathF.Abs(scale - _lastScale) > 0.01f;
        bool wakeDue = _lastFrame.HasNextWake && _clock.ElapsedMilliseconds >= _lastFrame.NextWakeMs;

        if (_dirty || sizeChanged || wakeDue)
        {
            _lastViewport = new Vector2(vpW, vpH);
            _lastScale = scale;
            RunHostFrameAndRender(vpW, vpH, scale);
        }
    }

    /// <summary>
    /// Handles transparent pass-through input for non-modal floating surfaces (e.g. [F9] NetPanel):
    /// pointer/wheel events outside the panel and unrelated gameplay keys pass straight through.
    /// </summary>
    public override void _Input(InputEvent @event)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null || _activeIsModal)
        {
            return;
        }

        if (HandleNonModalInput(@event))
        {
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void RunHostFrameAndRender(float vpW, float vpH, float scale)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }

        _dirty = false;
        string surfaceBefore = _activeSurfaceKey;
        ThingFrameResult frame = _host.Frame(_clock.ElapsedMilliseconds, vpW, vpH, scale);

        if (!string.IsNullOrEmpty(frame.ClipboardText))
        {
            DisplayServer.ClipboardSet(frame.ClipboardText);
        }

        // Detect TextInput focus exit -> commit/sanitize callback (Steward Ruling 1)
        bool nowImeActive = frame.Ime.Active;
        string nowImeNode = nowImeActive ? frame.Ime.Node : string.Empty;
        string nowImeText = nowImeActive ? frame.Ime.Text : string.Empty;

        if (_wasImeActive && (!nowImeActive || !string.Equals(_lastImeNode, nowImeNode, StringComparison.Ordinal)))
        {
            string exitedNode = _lastImeNode;
            string exitedText = _lastImeText;
            _wasImeActive = nowImeActive;
            _lastImeNode = nowImeNode;
            _lastImeText = nowImeText;

            if (_surfaces.TryGetValue(surfaceBefore, out var blurReg) && blurReg.TextInputBlurred is not null)
            {
                blurReg.TextInputBlurred(exitedNode, exitedText);
                // If ResetActiveSurfaceDrafts() ran synchronously and re-pumped the frame, stop here if no outbound commands remain.
                if (frame.Outbound.Length == 0 && string.Equals(_activeSurfaceKey, surfaceBefore, StringComparison.Ordinal))
                {
                    frame = _lastFrame;
                }
            }
        }
        else
        {
            _wasImeActive = nowImeActive;
            _lastImeNode = nowImeNode;
            _lastImeText = nowImeText;
        }

        // Dispatch outbound CommandInvocations with deferred surface switching so CommandResult
        // always drains into the owning surface before ClearSurface/ShowSurface runs.
        if (frame.Outbound.Length > 0 && _surfaces.TryGetValue(surfaceBefore, out var activeReg))
        {
            _inCommandDispatch = true;
            _pendingOp = PendingSurfaceOp.None;
            try
            {
                for (int i = 0; i < frame.Outbound.Length; i++)
                {
                    CommandInvocation inv = frame.Outbound[i];
                    CommandResult result = activeReg.CommandHandler(inv);
                    _host.AdmitCommandResult(activeReg.ProviderId, result);
                }

                // Drain admitted CommandResult(s) on the active surface before any switch/clear!
                frame = _host.Frame(_clock.ElapsedMilliseconds, vpW, vpH, scale);
                _wasImeActive = frame.Ime.Active;
                _lastImeNode = frame.Ime.Active ? frame.Ime.Node : string.Empty;
                _lastImeText = frame.Ime.Active ? frame.Ime.Text : string.Empty;
            }
            finally
            {
                _inCommandDispatch = false;
            }

            PendingSurfaceOp op = _pendingOp;
            string? nextProvider = _pendingProviderId;
            string? nextKey = _pendingSurfaceKey;
            bool nextModal = _pendingIsModal;
            _pendingOp = PendingSurfaceOp.None;
            _pendingProviderId = null;
            _pendingSurfaceKey = null;

            if (op == PendingSurfaceOp.Clear && nextKey is not null)
            {
                ExecuteClearSurface(nextKey);
                return;
            }
            if (op == PendingSurfaceOp.Show && nextProvider is not null && nextKey is not null)
            {
                ExecuteShowSurface(nextProvider, nextKey, nextModal);
                return;
            }
        }

        if (_pendingClearFocus)
        {
            ExecuteClearFocus();
            return;
        }

        if (_pendingDraftReset && _pointerButtonsDown == 0)
        {
            ExecuteResetActiveSurfaceDrafts();
            return;
        }

        _lastFrame = frame;
        UpdatePanelBoundsCache(surfaceBefore, frame);
        LogFrameDiagnostics(surfaceBefore, frame);
        SyncCursorShape(frame.CursorShape);

        if (_canvas is not null && IsInsideTree())
        {
            Action<string, string, Rect2, HbGpuCanvas, uint, uint>? onEmbed =
                _surfaces.TryGetValue(surfaceBefore, out var embedReg) ? embedReg.EmbedHandler : null;
            _renderer.Render(frame, _canvas, vpW, vpH, onEmbed);
        }
    }

    private void FlushActiveTextInputBlur()
    {
        if (!_wasImeActive || _activeSurfaceKey is null)
        {
            return;
        }
        string surface = _activeSurfaceKey;
        string node = _lastImeNode;
        string text = _lastImeText;
        _wasImeActive = false;
        _lastImeNode = string.Empty;
        _lastImeText = string.Empty;
        if (_surfaces.TryGetValue(surface, out var reg) && reg.TextInputBlurred is not null)
        {
            reg.TextInputBlurred(node, text);
        }
    }

    private void LogFrameDiagnostics(string surfaceKey, ThingFrameResult frame)
    {
        ThingDecodedDiagnostic[] diags = frame.Diagnostics;
        if (diags.Length == 0)
        {
            _lastLoggedDiagSignature = string.Empty;
            return;
        }

        ref readonly ThingDecodedDiagnostic first = ref diags[0];
        string sig = $"{surfaceKey}|{diags.Length}|{first.Code}|{first.Node}|{first.Detail}";
        if (!string.Equals(sig, _lastLoggedDiagSignature, StringComparison.Ordinal))
        {
            _lastLoggedDiagSignature = sig;
            GD.PushError($"ThingUiLayer[{surfaceKey}] diagnostics ({diags.Length}): code={first.Code} node={first.Node ?? "-"} detail={first.Detail}");
        }
    }

    private void UpdatePanelBoundsCache(string surfaceKey, ThingFrameResult frame)
    {
        ThingCmd[] cmds = frame.Commands;
        for (int i = 0; i < cmds.Length; i++)
        {
            ref readonly ThingCmd c = ref cmds[i];
            if (c.Kind == ThingNative.CmdFillRect && c.W >= 40f && c.H >= 40f)
            {
                if (c.W >= _lastViewport.X - 4f && c.H >= _lastViewport.Y - 4f)
                {
                    continue;
                }
                _panelBoundsCache[surfaceKey] = new Rect2(c.X, c.Y, c.W, c.H);
                return;
            }
        }
    }

    private bool IsPointerOverNonModalPanel(Vector2 pos)
    {
        if (_activeSurfaceKey is null)
        {
            return false;
        }
        if (_panelBoundsCache.TryGetValue(_activeSurfaceKey, out Rect2 panelRect) && panelRect.HasPoint(pos))
        {
            return true;
        }
        return _lastFrame.WantsPointer;
    }

    private void SyncCursorShape(uint cursorShape)
    {
        if (cursorShape == _lastCursorShape)
        {
            return;
        }
        _lastCursorShape = cursorShape;
        if (_activeIsModal && _inputControl is not null)
        {
            _inputControl.MouseDefaultCursorShape = cursorShape switch
            {
                ThingNative.CursorPointer => Control.CursorShape.PointingHand,
                ThingNative.CursorText => Control.CursorShape.Ibeam,
                ThingNative.CursorEwResize => Control.CursorShape.Hsize,
                ThingNative.CursorNsResize => Control.CursorShape.Vsize,
                _ => Control.CursorShape.Arrow
            };
        }
        else if (!_activeIsModal)
        {
            DisplayServer.CursorSetShape(cursorShape switch
            {
                ThingNative.CursorPointer => DisplayServer.CursorShape.PointingHand,
                ThingNative.CursorText => DisplayServer.CursorShape.Ibeam,
                ThingNative.CursorEwResize => DisplayServer.CursorShape.Hsize,
                ThingNative.CursorNsResize => DisplayServer.CursorShape.Vsize,
                _ => DisplayServer.CursorShape.Arrow
            });
        }
    }

    private void ResetCursorShape()
    {
        if (_lastCursorShape != ThingNative.CursorDefault)
        {
            _lastCursorShape = ThingNative.CursorDefault;
            DisplayServer.CursorSetShape(DisplayServer.CursorShape.Arrow);
        }
    }

    private void OnControlFocusChanged(bool focused)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null || !_activeIsModal)
        {
            return;
        }
        _host.PushFocus(focused);
        _dirty = true;
    }

    private void OnPointerExit()
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null || !_activeIsModal)
        {
            return;
        }
        _embedPointerCaptured = false;
        _host.PushPointerCancel();
        _dirty = true;
    }

    private bool HandleModalGuiInput(InputEvent @event)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null || !_activeIsModal)
        {
            return false;
        }

        if (_surfaces.TryGetValue(_activeSurfaceKey, out var activeReg) &&
            activeReg.EmbedPointerInputHandler is not null &&
            (@event is InputEventMouseMotion || @event is InputEventMouseButton))
        {
            bool allowEmbedRoute = _embedPointerCaptured ||
                (_pointerButtonsDown == 0 &&
                 (@event is InputEventMouseMotion || (@event is InputEventMouseButton mbEmb && mbEmb.Pressed)));

            if (allowEmbedRoute && activeReg.EmbedPointerInputHandler(@event))
            {
                if (@event is InputEventMouseButton mbConsumed &&
                    mbConsumed.ButtonIndex is not (MouseButton.WheelUp or MouseButton.WheelDown or MouseButton.WheelLeft or MouseButton.WheelRight))
                {
                    _embedPointerCaptured = mbConsumed.Pressed;
                }
                if (@event is InputEventMouseMotion motion)
                {
                    _host.PushPointerMove(motion.Position.X, motion.Position.Y, MapModifiers(motion));
                }
                _dirty = true;
                PumpNow();
                return true;
            }

            if (@event is InputEventMouseButton mbPass && !mbPass.Pressed)
            {
                _embedPointerCaptured = false;
            }
        }

        switch (@event)
        {
            case InputEventMouseMotion mm:
                _host.PushPointerMove(mm.Position.X, mm.Position.Y, MapModifiers(mm));
                _dirty = true;
                return true;

            case InputEventMouseButton mb:
                return HandlePointerButtonOrWheel(mb, isModal: true);

            case InputEventKey key:
                return HandleKeyEvent(key, isModal: true);
        }

        return false;
    }

    private bool HandleNonModalInput(InputEvent @event)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return false;
        }

        if (_surfaces.TryGetValue(_activeSurfaceKey, out var activeReg) &&
            activeReg.EmbedPointerInputHandler is not null &&
            (@event is InputEventMouseMotion || @event is InputEventMouseButton))
        {
            if (activeReg.EmbedPointerInputHandler(@event))
            {
                if (@event is InputEventMouseMotion motion)
                {
                    _host.PushPointerMove(motion.Position.X, motion.Position.Y, MapModifiers(motion));
                }
                _dirty = true;
                PumpNow();
                return true;
            }
        }

        switch (@event)
        {
            case InputEventMouseMotion mm:
            {
                _host.PushPointerMove(mm.Position.X, mm.Position.Y, MapModifiers(mm));
                _dirty = true;
                // Only consume motion if actively dragging inside the non-modal panel
                return _nonModalPointerCaptured;
            }

            case InputEventMouseButton mb:
                return HandlePointerButtonOrWheel(mb, isModal: false);

            case InputEventKey key:
                return HandleKeyEvent(key, isModal: false);
        }

        return false;
    }

    private bool HandlePointerButtonOrWheel(InputEventMouseButton mb, bool isModal)
    {
        uint mods = MapModifiers(mb);
        bool isWheel = mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown ||
                       mb.ButtonIndex == MouseButton.WheelLeft || mb.ButtonIndex == MouseButton.WheelRight;

        if (!isModal)
        {
            bool overPanel = IsPointerOverNonModalPanel(mb.Position);
            if (isWheel)
            {
                if (!overPanel)
                {
                    return false; // Pass wheel straight through to gameplay camera zoom!
                }
                if (!mb.Pressed)
                {
                    return true;
                }
                PushWheelEvent(mb, mods);
                return true;
            }

            if (!overPanel && !_nonModalPointerCaptured)
            {
                // Click outside non-modal panel: if a TextInput was focused, forward down-press to blur & sanitize,
                // then return false so the click passes through to gameplay!
                if (mb.Pressed && _lastFrame.Ime.Active)
                {
                    _host!.PushPointerButton(true, mb.Position.X, mb.Position.Y, ThingNative.ButtonPrimary, mods);
                    _host.PushPointerButton(false, mb.Position.X, mb.Position.Y, ThingNative.ButtonPrimary, mods);
                    PumpNow();
                }
                return false;
            }
        }
        else if (isWheel)
        {
            if (mb.Pressed)
            {
                PushWheelEvent(mb, mods);
            }
            return true;
        }

        uint? btn = mb.ButtonIndex switch
        {
            MouseButton.Left => ThingNative.ButtonPrimary,
            MouseButton.Right => ThingNative.ButtonSecondary,
            MouseButton.Middle => ThingNative.ButtonMiddle,
            _ => null
        };
        if (!btn.HasValue)
        {
            return false;
        }

        if (isModal && mb.Pressed && _inputControl is not null && !_inputControl.HasFocus())
        {
            _inputControl.GrabFocus();
        }

        if (mb.Pressed)
        {
            _pointerButtonsDown++;
            if (!isModal)
            {
                _nonModalPointerCaptured = true;
            }
        }
        else
        {
            _pointerButtonsDown = Math.Max(0, _pointerButtonsDown - 1);
            if (!isModal && _pointerButtonsDown == 0)
            {
                _nonModalPointerCaptured = false;
            }
        }

        _host!.PushPointerButton(mb.Pressed, mb.Position.X, mb.Position.Y, btn.Value, mods);
        _dirty = true;
        PumpNow();
        return true;
    }

    private void PushWheelEvent(InputEventMouseButton mb, uint mods)
    {
        float factor = mb.Factor > 0f ? mb.Factor : 1f;
        float dx = mb.ButtonIndex == MouseButton.WheelRight ? factor : mb.ButtonIndex == MouseButton.WheelLeft ? -factor : 0f;
        float dy = mb.ButtonIndex == MouseButton.WheelDown ? factor : mb.ButtonIndex == MouseButton.WheelUp ? -factor : 0f;
        _host!.PushWheel(mb.Position.X, mb.Position.Y, dx, dy, ThingNative.WheelLines, mods);
        _dirty = true;
    }

    private bool HandleKeyEvent(InputEventKey key, bool isModal)
    {
        if (!key.Pressed)
        {
            return false;
        }

        uint mods = MapModifiers(key);
        bool ctrlOrMeta = (mods & (ThingNative.ModCtrl | ThingNative.ModMeta)) != 0;
        bool alt = (mods & ThingNative.ModAlt) != 0;
        bool shift = (mods & ThingNative.ModShift) != 0;

        // Escape coordination: only consume Escape if Thing closes an open Select chooser or modal Overlay.
        if (key.Keycode == Key.Escape && !ctrlOrMeta && !alt)
        {
            bool hadOpenChooser = _lastFrame.WantsKeyboard && !_lastFrame.Ime.Active;
            int prevCmdCount = _lastFrame.Commands.Length;
            string? prevSurface = _activeSurfaceKey;

            _host!.PushKey(ThingNative.KeyEscape, 0u, mods, key.Echo);
            PumpNow();

            bool consumedByThing = !string.Equals(_activeSurfaceKey, prevSurface, StringComparison.Ordinal)
                || (hadOpenChooser && _lastFrame.Commands.Length < prevCmdCount);
            return consumedByThing;
        }

        // On non-modal surfaces when no TextInput is focused, only handle keys Thing actively consumes;
        // let all gameplay keys (W/A/S/D, E, M, F1..F12, etc.) pass straight through!
        if (!isModal && !_lastFrame.Ime.Active)
        {
            bool isTab = key.Keycode == Key.Tab && !ctrlOrMeta && !alt;
            bool isFocusedControlKey = _lastFrame.WantsKeyboard && !ctrlOrMeta && !alt && (
                key.Keycode is Key.Enter or Key.KpEnter or Key.Space
                    or Key.Up or Key.Down or Key.Left or Key.Right
                    or Key.Home or Key.End or Key.Pageup or Key.Pagedown);

            if (!isTab && !isFocusedControlKey)
            {
                return false;
            }
        }

        // Paste: Ctrl+V / Cmd+V / Shift+Insert -> THING_INPUT_TEXT from OS clipboard
        if ((ctrlOrMeta && !alt && key.Keycode == Key.V) ||
            (shift && !ctrlOrMeta && !alt && key.Keycode == Key.Insert))
        {
            if (!_lastFrame.Ime.Active && !isModal)
            {
                return false;
            }
            string clip = DisplayServer.ClipboardGet();
            if (!string.IsNullOrEmpty(clip))
            {
                _host!.PushText(clip);
                _dirty = true;
                PumpNow();
            }
            return true;
        }

        bool pushedAny = false;
        if (TryMapThingKey(key, out uint keyKind, out uint keyCode))
        {
            _host!.PushKey(keyKind, keyCode, mods, key.Echo);
            pushedAny = true;
        }

        // Printable non-cmd text: TextInput consumes Text, while Button/Toggle/Select consumes Key::Char(' ')
        if (!ctrlOrMeta && !alt && key.Unicode >= 32 && key.Unicode != 127)
        {
            string s = char.ConvertFromUtf32((int)key.Unicode);
            _host!.PushText(s);
            pushedAny = true;
        }

        if (pushedAny)
        {
            _dirty = true;
            PumpNow();
            if (key.Keycode is >= Key.F1 and <= Key.F24 && !_lastFrame.Ime.Active)
            {
                return false;
            }
            return _lastFrame.WantsKeyboard || _lastFrame.Ime.Active;
        }
        return false;
    }

    private void GetViewportMetrics(out float vpW, out float vpH, out float scale)
    {
        Viewport? vp = GetViewport();
        if (vp is null)
        {
            vpW = 1280f;
            vpH = 720f;
            scale = 1f;
            return;
        }

        Vector2 vis = vp.GetVisibleRect().Size;
        vpW = MathF.Max(2f, vis.X);
        vpH = MathF.Max(2f, vis.Y);
        Vector2 stretch = vp.GetStretchTransform().Scale;
        scale = MathF.Max(0.25f, MathF.Max(stretch.X, stretch.Y));
    }

    private static uint MapModifiers(InputEventWithModifiers ev)
    {
        uint m = 0u;
        if (ev.ShiftPressed) m |= ThingNative.ModShift;
        if (ev.CtrlPressed) m |= ThingNative.ModCtrl;
        if (ev.AltPressed) m |= ThingNative.ModAlt;
        if (ev.MetaPressed) m |= ThingNative.ModMeta;
        return m;
    }

    private static bool TryMapThingKey(InputEventKey key, out uint keyKind, out uint keyCode)
    {
        keyCode = 0u;
        switch (key.Keycode)
        {
            case Key.Enter:
            case Key.KpEnter:
                keyKind = ThingNative.KeyEnter;
                return true;
            case Key.Tab:
                keyKind = ThingNative.KeyTab;
                return true;
            case Key.Backspace:
                keyKind = ThingNative.KeyBackspace;
                return true;
            case Key.Delete:
                keyKind = ThingNative.KeyDelete;
                return true;
            case Key.Escape:
                keyKind = ThingNative.KeyEscape;
                return true;
            case Key.Left:
                keyKind = ThingNative.KeyLeft;
                return true;
            case Key.Right:
                keyKind = ThingNative.KeyRight;
                return true;
            case Key.Up:
                keyKind = ThingNative.KeyUp;
                return true;
            case Key.Down:
                keyKind = ThingNative.KeyDown;
                return true;
            case Key.Home:
                keyKind = ThingNative.KeyHome;
                return true;
            case Key.End:
                keyKind = ThingNative.KeyEnd;
                return true;
            case Key.Pageup:
                keyKind = ThingNative.KeyPageUp;
                return true;
            case Key.Pagedown:
                keyKind = ThingNative.KeyPageDown;
                return true;
            case Key.Insert:
                keyKind = ThingNative.KeyInsert;
                return true;
            case Key.Space:
                keyKind = ThingNative.KeyChar;
                keyCode = ' ';
                return true;
            case >= Key.F1 and <= Key.F24:
                keyKind = ThingNative.KeyF;
                keyCode = (uint)(key.Keycode - Key.F1 + 1);
                return true;
            case >= Key.A and <= Key.Z:
                keyKind = ThingNative.KeyChar;
                keyCode = (uint)(key.ShiftPressed ? ('A' + (key.Keycode - Key.A)) : ('a' + (key.Keycode - Key.A)));
                return true;
            default:
                if (key.Unicode >= 32 && key.Unicode != 127)
                {
                    keyKind = ThingNative.KeyChar;
                    keyCode = (uint)key.Unicode;
                    return true;
                }
                keyKind = 0u;
                return false;
        }
    }

    public override void _ExitTree()
    {
        ReleaseResources();
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseResources();
        base.Dispose(disposing);
    }

    private void ReleaseResources()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _host?.Dispose();
        _host = null;
    }
}
