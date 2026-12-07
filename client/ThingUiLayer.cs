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
/// Thing 2 UI surfaces (<c>Layer = 21</c> during Cut 14c-1).
/// </summary>
public sealed partial class ThingUiLayer : CanvasLayer
{
    public const string DefaultProviderId = "rtd.ui";

    private sealed class SurfaceRegistration
    {
        public required string ProviderId { get; init; }
        public required string SurfaceKey { get; init; }
        public required Func<CommandInvocation, CommandResult> CommandHandler { get; init; }
        public Action<string, string>? TextInputBlurred { get; init; }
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
            if (_owner.HandleGuiInput(@event))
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
    private bool _dirty = true;
    private bool _wasImeActive;
    private string _lastImeNode = string.Empty;
    private string _lastImeText = string.Empty;
    private uint _lastCursorShape = ThingNative.CursorDefault;
    private Vector2 _lastViewport = new(1280f, 720f);
    private float _lastScale = 1f;
    private bool _disposed;

    public ThingUiLayer()
    {
        Layer = 21;
        Visible = false;
    }

    public string? ActiveSurfaceKey => _activeSurfaceKey;
    public bool WantsPointer => _activeSurfaceKey is not null && _lastFrame.WantsPointer;
    public bool WantsKeyboard => _activeSurfaceKey is not null && _lastFrame.WantsKeyboard;
    public bool IsTextInputFocused => _activeSurfaceKey is not null && _lastFrame.Ime.Active;
    public string? FocusedInputNodeId => IsTextInputFocused ? _lastFrame.Ime.Node : null;
    public string LiveImeText => IsTextInputFocused ? _lastFrame.Ime.Text : string.Empty;
    public HbGpuCanvas OverlayCanvas => _canvas;
    public ThingFrameResult LastFrame => _lastFrame;

    public bool IsSurfaceActive(string surfaceKey) =>
        string.Equals(_activeSurfaceKey, surfaceKey, StringComparison.Ordinal);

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
        Action<string, string>? onTextInputBlurred = null)
    {
        EnsureHostInitialized();
        _surfaces[doc.RecordKey] = new SurfaceRegistration
        {
            ProviderId = doc.ProviderId,
            SurfaceKey = doc.RecordKey,
            CommandHandler = handler,
            TextInputBlurred = onTextInputBlurred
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

    public void ShowSurface(string providerId, string surfaceKey)
    {
        EnsureHostInitialized();
        if (string.Equals(_activeSurfaceKey, surfaceKey, StringComparison.Ordinal) &&
            string.Equals(_activeProviderId, providerId, StringComparison.Ordinal))
        {
            _dirty = true;
            return;
        }

        FlushActiveTextInputBlur();

        _activeProviderId = providerId;
        _activeSurfaceKey = surfaceKey;
        _host!.ShowSurface(providerId, surfaceKey);
        _host.PushFocus(true);

        Visible = true;
        if (_inputControl is not null)
        {
            _inputControl.Visible = true;
            _inputControl.MouseFilter = Control.MouseFilterEnum.Stop;
            if (IsInsideTree())
            {
                _inputControl.GrabFocus();
            }
        }

        _dirty = true;
        PumpNow();
    }

    public void ClearSurface(string surfaceKey)
    {
        if (!string.Equals(_activeSurfaceKey, surfaceKey, StringComparison.Ordinal))
        {
            return;
        }

        FlushActiveTextInputBlur();

        _activeProviderId = null;
        _activeSurfaceKey = null;
        _wasImeActive = false;
        _lastImeNode = string.Empty;
        _lastImeText = string.Empty;
        _lastFrame = ThingFrameResult.Empty;

        if (_host is not null && !_host.IsDisposed)
        {
            _host.ClearSurface();
        }

        Visible = false;
        if (_inputControl is not null)
        {
            _inputControl.ReleaseFocus();
            _inputControl.Visible = false;
            _inputControl.MouseFilter = Control.MouseFilterEnum.Ignore;
            _inputControl.MouseDefaultCursorShape = Control.CursorShape.Arrow;
        }
        _lastCursorShape = ThingNative.CursorDefault;

        if (_canvas is not null && IsInsideTree())
        {
            _canvas.BeginFrame();
            _canvas.EndFrameAndSubmit();
        }
    }

    public void ClearFocus()
    {
        if (_host is null || _host.IsDisposed)
        {
            return;
        }
        FlushActiveTextInputBlur();
        _host.PushFocus(false);
        _host.PushFocus(true);
        _dirty = true;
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
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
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

    private void RunHostFrameAndRender(float vpW, float vpH, float scale)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }

        _dirty = false;
        string surfaceBefore = _activeSurfaceKey;
        ThingFrameResult frame = _host.Frame(_clock.ElapsedMilliseconds, vpW, vpH, scale);

        // Handle outbound clipboard copy/cut from Thing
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

            if (_surfaces.TryGetValue(surfaceBefore, out var reg) && reg.TextInputBlurred is not null)
            {
                reg.TextInputBlurred(exitedNode, exitedText);
            }
        }
        else
        {
            _wasImeActive = nowImeActive;
            _lastImeNode = nowImeNode;
            _lastImeText = nowImeText;
        }

        // Dispatch outbound CommandInvocations and immediately admit CommandResult
        if (frame.Outbound.Length > 0 && _surfaces.TryGetValue(surfaceBefore, out var activeReg))
        {
            bool admittedAny = false;
            for (int i = 0; i < frame.Outbound.Length; i++)
            {
                CommandInvocation inv = frame.Outbound[i];
                CommandResult result = activeReg.CommandHandler(inv);
                _host.AdmitCommandResult(activeReg.ProviderId, result);
                admittedAny = true;
            }

            // If command handler switched or cleared the surface, stop rendering the old surface
            if (!string.Equals(_activeSurfaceKey, surfaceBefore, StringComparison.Ordinal))
            {
                return;
            }

            // Re-pump immediately so state/draft updates from the command reflect on this same frame
            if (admittedAny)
            {
                frame = _host.Frame(_clock.ElapsedMilliseconds, vpW, vpH, scale);
                _wasImeActive = frame.Ime.Active;
                _lastImeNode = frame.Ime.Active ? frame.Ime.Node : string.Empty;
                _lastImeText = frame.Ime.Active ? frame.Ime.Text : string.Empty;
            }
        }

        _lastFrame = frame;
        UpdatePanelBoundsCache(surfaceBefore, frame);
        SyncCursorShape(frame.CursorShape);

        if (_canvas is not null && IsInsideTree())
        {
            _renderer.Render(frame, _canvas, vpW, vpH);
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

    private void UpdatePanelBoundsCache(string surfaceKey, ThingFrameResult frame)
    {
        // First non-trivial FillRect is the primary painted panel container for floating overlays (e.g. [F9] NetPanel).
        ThingCmd[] cmds = frame.Commands;
        for (int i = 0; i < cmds.Length; i++)
        {
            ref readonly ThingCmd c = ref cmds[i];
            if (c.Kind == ThingNative.CmdFillRect && c.W >= 40f && c.H >= 40f)
            {
                // Ignore full-viewport scrims when looking for panel bounds
                if (c.W >= _lastViewport.X - 4f && c.H >= _lastViewport.Y - 4f)
                {
                    continue;
                }
                _panelBoundsCache[surfaceKey] = new Rect2(c.X, c.Y, c.W, c.H);
                return;
            }
        }
    }

    private void SyncCursorShape(uint cursorShape)
    {
        if (_inputControl is null || cursorShape == _lastCursorShape)
        {
            return;
        }
        _lastCursorShape = cursorShape;
        _inputControl.MouseDefaultCursorShape = cursorShape switch
        {
            ThingNative.CursorPointer => Control.CursorShape.PointingHand,
            ThingNative.CursorText => Control.CursorShape.Ibeam,
            ThingNative.CursorEwResize => Control.CursorShape.Hsize,
            ThingNative.CursorNsResize => Control.CursorShape.Vsize,
            _ => Control.CursorShape.Arrow
        };
    }

    private void OnControlFocusChanged(bool focused)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }
        _host.PushFocus(focused);
        _dirty = true;
    }

    private void OnPointerExit()
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return;
        }
        _host.PushPointerCancel();
        _dirty = true;
    }

    private bool HandleGuiInput(InputEvent @event)
    {
        if (_host is null || _host.IsDisposed || _activeSurfaceKey is null)
        {
            return false;
        }

        switch (@event)
        {
            case InputEventMouseMotion mm:
            {
                _host.PushPointerMove(mm.Position.X, mm.Position.Y, MapModifiers(mm));
                _dirty = true;
                return true;
            }

            case InputEventMouseButton mb:
            {
                uint mods = MapModifiers(mb);
                if (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown ||
                    mb.ButtonIndex == MouseButton.WheelLeft || mb.ButtonIndex == MouseButton.WheelRight)
                {
                    if (!mb.Pressed)
                    {
                        return true;
                    }
                    float factor = mb.Factor > 0f ? mb.Factor : 1f;
                    float dx = mb.ButtonIndex == MouseButton.WheelRight ? factor : mb.ButtonIndex == MouseButton.WheelLeft ? -factor : 0f;
                    float dy = mb.ButtonIndex == MouseButton.WheelDown ? factor : mb.ButtonIndex == MouseButton.WheelUp ? -factor : 0f;
                    _host.PushWheel(mb.Position.X, mb.Position.Y, dx, dy, ThingNative.WheelLines, mods);
                    _dirty = true;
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

                if (mb.Pressed && !_inputControl.HasFocus())
                {
                    _inputControl.GrabFocus();
                }

                _host.PushPointerButton(mb.Pressed, mb.Position.X, mb.Position.Y, btn.Value, mods);
                _dirty = true;
                PumpNow();
                return true;
            }

            case InputEventKey key:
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

                    _host.PushKey(ThingNative.KeyEscape, 0u, mods, key.Echo);
                    PumpNow();

                    bool consumedByThing = !string.Equals(_activeSurfaceKey, prevSurface, StringComparison.Ordinal)
                        || (hadOpenChooser && _lastFrame.Commands.Length < prevCmdCount);
                    return consumedByThing;
                }

                // Paste: Ctrl+V / Cmd+V / Shift+Insert -> THING_INPUT_TEXT from OS clipboard
                if ((ctrlOrMeta && !alt && key.Keycode == Key.V) ||
                    (shift && !ctrlOrMeta && !alt && key.Keycode == Key.Insert))
                {
                    string clip = DisplayServer.ClipboardGet();
                    if (!string.IsNullOrEmpty(clip))
                    {
                        _host.PushText(clip);
                        _dirty = true;
                        PumpNow();
                    }
                    return true;
                }

                bool pushedAny = false;
                if (TryMapThingKey(key, out uint keyKind, out uint keyCode))
                {
                    _host.PushKey(keyKind, keyCode, mods, key.Echo);
                    pushedAny = true;
                }

                // Printable non-cmd text: TextInput consumes Text, while Button/Toggle/Select consumes Key::Char(' ')
                if (!ctrlOrMeta && !alt && key.Unicode >= 32 && key.Unicode != 127)
                {
                    string s = char.ConvertFromUtf32((int)key.Unicode);
                    _host.PushText(s);
                    pushedAny = true;
                }

                if (pushedAny)
                {
                    _dirty = true;
                    PumpNow();
                    // Never swallow function keys (e.g. [F9] NetPanel toggle) when no TextInput is focused
                    if (key.Keycode is >= Key.F1 and <= Key.F24 && !_lastFrame.Ime.Active)
                    {
                        return false;
                    }
                    return _lastFrame.WantsKeyboard || _lastFrame.Ime.Active;
                }
                return false;
            }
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
