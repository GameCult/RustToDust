using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.HbGpu;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Aetheria-inspired visual ANSI-104 keyboard + 5-button mouse and visual Gamepad input configurator.
/// Supports live key/button-press highlighting, rainbow HSV action color-coding, collision-free
/// floating callouts with angled leader lines, category filtering, search, dual click-to-capture
/// and drag-and-drop rebinding, conflict displacement feedback, and reset-to-defaults —
/// rendered directly onto the shared Thing <see cref="HbGpuCanvas"/> inside <see cref="EmbedNode"/>.
/// </summary>
public sealed class ControlsInputPane : IDisposable
{
    public const int MaxUnassignedChips = SettingsSurfaceBuilder.MaxUnassignedChips;

    private readonly InputBindings _bindings;
    private readonly bool _persistChanges;

    private ControlsInputMode _inputMode = ControlsInputMode.KeyboardMouse;
    private int _activeCategoryFilter = -1; // -1 = ALL, 0..3 = InputActionCategory
    private string _searchQuery = string.Empty;
    private InputLabelLayoutResult _layout = null!;

    // Gamepad mode UI state (hitboxes rebuilt each render / pointer check)
    private readonly List<InputActionDescriptor> _filteredGamepadActions = new(32);
    private readonly List<(InputActionId ActionId, Rect2 Rect)> _gamepadRowRects = new(32);
    private readonly List<(InputBindingCode Code, string ShortBadge, Rect2 Rect)> _gamepadDiagramRects = new(20);
    private int _gamepadScrollRow;
    private InputActionId? _hoveredGamepadAction;
    private InputBindingCode _hoveredGamepadControl;

    // Capture ("Listening...") state
    private InputActionId? _listeningAction;
    private int _listeningSlot;

    // Drag-and-drop rebinding state
    private InputActionId? _dragAction;
    private int _dragSlot;
    private bool _dragActive;
    private bool _diagramPressActive;
    private MouseButton? _suppressNextReleaseButton;
    private Vector2 _dragStartPos;
    private Vector2 _pointerPos;
    private KeyCapDef? _hoveredKey;
    private PlacedActionLabel? _hoveredLabel;

    // Live hardware press highlight state
    private readonly HashSet<InputBindingCode> _livePressedCodes = new();
    private float _wheelUpFlash;
    private float _wheelDownFlash;

    // Cached layout metrics for mapping between unit coords and screen pixels inside EmbedNode rect
    private Rect2 _lastDiagramRect;
    private float _unitScale = 24f;
    private Vector2 _originPx = Vector2.Zero;

    private string _statusText = "Click any key or badge to rebind (right-click for Secondary), or drag to assign.";
    private int _statusColorKind; // 0=muted, 1=cyan, 2=gold, 3=red
    private bool _disposed;

    public ControlsInputPane(InputBindings bindings, bool persistChanges = true)
    {
        _bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistChanges = persistChanges;
        _bindings.Changed += OnBindingsChanged;
        RecomputeLayout();
    }

    public event Action? StateChanged;

    public bool IsListeningForCapture => _listeningAction.HasValue;
    public ControlsInputMode InputMode => _inputMode;
    public int ActiveCategoryFilter => _activeCategoryFilter;
    public string SearchQuery => _searchQuery;
    public string StatusText => _statusText;
    public int StatusColorKind => _statusColorKind;
    public int ActivePlacedLabelCount => _layout?.PlacedLabels.Count ?? 0;
    public int UnassignedActionCount => _inputMode == ControlsInputMode.Gamepad ? 0 : (_layout?.UnassignedActions.Count ?? 0);
    public Vector2 DiagramSize => _lastDiagramRect.Size;

    public void SetInputMode(ControlsInputMode mode)
    {
        if (_inputMode == mode)
        {
            return;
        }
        CancelDrag();
        _listeningAction = null;
        _suppressNextReleaseButton = null;
        _inputMode = mode;
        _gamepadScrollRow = 0;
        _hoveredGamepadAction = null;
        _hoveredGamepadControl = InputBindingCode.None;
        _statusText = mode == ControlsInputMode.Gamepad
            ? "Click any action or controller button to rebind (right-click to unbind). Sticks: LS Drive, RS Aim."
            : "Click any key or badge to rebind (right-click for Secondary), or drag to assign.";
        _statusColorKind = 0;
        RecomputeLayout();
    }

    public string GetUnassignedSummaryText()
    {
        if (_inputMode == ControlsInputMode.Gamepad)
        {
            return "LS: DRIVE / STRAFE  ·  RS: AIM TURRET  ·  START: PAUSE (RESERVED)  ·  CLICK ANY SLOT TO REBIND";
        }
        if (_layout.UnassignedActions.Count == 0)
        {
            return _activeCategoryFilter < 0 && string.IsNullOrEmpty(_searchQuery)
                ? $"All {InputActionCatalog.All.Count} actions bound."
                : $"Showing {_layout.PlacedLabels.Count} filtered bound actions";
        }
        return $"UNASSIGNED ({_layout.UnassignedActions.Count}):";
    }

    public bool TryGetUnassignedChip(int index, out string text)
    {
        if (_layout is not null && index >= 0 && index < Math.Min(MaxUnassignedChips, _layout.UnassignedActions.Count))
        {
            text = _layout.UnassignedActions[index].DisplayText;
            return true;
        }
        text = string.Empty;
        return false;
    }

    public string GetOverflowUnassignedText()
    {
        int total = _layout?.UnassignedActions.Count ?? 0;
        return total > MaxUnassignedChips ? $"+{total - MaxUnassignedChips} more" : string.Empty;
    }

    public void ActivateUnassignedChip(int index)
    {
        if (_layout is null || index < 0 || index >= _layout.UnassignedActions.Count)
        {
            return;
        }
        BeginCapture(_layout.UnassignedActions[index].ActionId, InputBindings.SlotPrimary);
    }

    internal bool TryGetPlacedActionScreenCenter(InputActionId actionId, Rect2 embedRect, out Vector2 center)
    {
        if (_layout is null || embedRect.Size.X < 40f || embedRect.Size.Y < 40f)
        {
            center = default;
            return false;
        }
        ComputeUnitTransform(embedRect);
        for (int i = 0; i < _layout.PlacedLabels.Count; i++)
        {
            if (_layout.PlacedLabels[i].ActionId == actionId)
            {
                center = UnitRectToPx(_layout.PlacedLabels[i].LabelRect).GetCenter();
                return true;
            }
        }
        center = default;
        return false;
    }

    public bool HasAnyLabelOverlap()
    {
        if (_layout is null) return false;
        var labels = _layout.PlacedLabels;
        for (int i = 0; i < labels.Count; i++)
        {
            for (int j = i + 1; j < labels.Count; j++)
            {
                if (labels[i].LabelRect.Overlaps(labels[j].LabelRect))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bindings.Changed -= OnBindingsChanged;
    }

    public void Tick(float dt)
    {
        bool needsRedraw = false;
        if (_wheelUpFlash > 0f)
        {
            _wheelUpFlash = MathF.Max(0f, _wheelUpFlash - dt);
            needsRedraw = true;
        }
        if (_wheelDownFlash > 0f)
        {
            _wheelDownFlash = MathF.Max(0f, _wheelDownFlash - dt);
            needsRedraw = true;
        }
        if (needsRedraw)
        {
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Called from <see cref="SettingsOverlay"/> / <see cref="Main._Input"/> while Controls is open.
    /// Tracks live pressed keys/buttons for diagram highlight, and consumes input when Listening.
    /// </summary>
    public bool HandleOverlayInput(InputEvent @event, Rect2 cancelBtnRect, Rect2 unbindBtnRect)
    {
        UpdateLivePressHighlight(@event);

        // Consume the matching MouseUp from a mouse-button capture BEFORE checking _listeningAction,
        // because CompleteCapture clears _listeningAction on MouseDown.
        if (@event is InputEventMouseButton mbRel && !mbRel.Pressed && _suppressNextReleaseButton == mbRel.ButtonIndex)
        {
            _suppressNextReleaseButton = null;
            _diagramPressActive = false;
            return true;
        }

        if (!_listeningAction.HasValue)
        {
            return false;
        }

        bool capturingGamepad = _listeningSlot == InputBindings.SlotGamepad;

        // GP START cancels any active capture (KB+M or Gamepad) cleanly without leaking into Pause
        if (@event is InputEventJoypadButton jbStart && jbStart.ButtonIndex == JoyButton.Start)
        {
            if (jbStart.Pressed)
            {
                CancelCapture("Rebind cancelled.");
            }
            return true;
        }

        if (@event is InputEventKey key)
        {
            if (!key.Pressed || key.Echo)
            {
                return true;
            }

            if (key.Keycode == Key.Escape)
            {
                CancelCapture("Rebind cancelled.");
                return true;
            }

            if (key.Keycode == Key.Delete)
            {
                UnbindActiveCapture();
                return true;
            }

            if (capturingGamepad)
            {
                return true;
            }

            var code = GodotInputMapper.ToBindingCode(key);
            if (!code.IsEmpty)
            {
                CompleteCapture(code);
            }
            return true;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (!mb.Pressed)
            {
                return false;
            }

            if (mb.ButtonIndex == MouseButton.Left &&
                ((cancelBtnRect.Size.X > 1f && cancelBtnRect.HasPoint(mb.Position)) ||
                 (unbindBtnRect.Size.X > 1f && unbindBtnRect.HasPoint(mb.Position))))
            {
                return false;
            }

            if (capturingGamepad)
            {
                return true;
            }

            var code = GodotInputMapper.ToBindingCode(mb);
            if (!code.IsEmpty)
            {
                _suppressNextReleaseButton = mb.ButtonIndex;
                _diagramPressActive = false;
                CompleteCapture(code);
            }
            return true;
        }

        if (capturingGamepad && @event is InputEventJoypadButton jb)
        {
            if (!jb.Pressed)
            {
                return true;
            }
            var code = GodotInputMapper.ToBindingCode(jb);
            if (!code.IsEmpty)
            {
                CompleteCapture(code);
            }
            return true;
        }

        if (capturingGamepad && @event is InputEventJoypadMotion jm)
        {
            if (MathF.Abs(jm.AxisValue) >= GodotInputMapper.JoyAxisCaptureDeadzone)
            {
                var code = GodotInputMapper.ToBindingCode(jm);
                if (!code.IsEmpty)
                {
                    CompleteCapture(code);
                    return true;
                }
            }
            return true;
        }

        return false;
    }

    public void UnbindActiveCapture()
    {
        if (_listeningAction is not { } action)
        {
            return;
        }
        int slot = _listeningSlot;
        _listeningAction = null;
        _suppressNextReleaseButton = null;
        bool unbound = _bindings.Unbind(action, slot, persist: _persistChanges);
        var desc = InputActionCatalog.Get(action);
        SetStatus(
            unbound
                ? $"Unbound {desc.DisplayName} ({SlotLabel(slot)})."
                : $"{desc.DisplayName} ({SlotLabel(slot)}) is already unbound.",
            colorKind: 2);
        RecomputeLayout();
    }

    public void ResetDefaultsWithStatus()
    {
        CancelDrag();
        _listeningAction = null;
        _suppressNextReleaseButton = null;
        _bindings.ResetAllToDefaults(persist: _persistChanges);
        SetStatus("Controls reset to defaults.", colorKind: 1);
        RecomputeLayout();
    }

    public void SelectCategoryFilter(int categoryIndex)
    {
        _activeCategoryFilter = categoryIndex;
        RecomputeLayout();
    }

    public void SetSearchText(string text)
    {
        string next = (text ?? string.Empty).Trim();
        if (!string.Equals(_searchQuery, next, StringComparison.Ordinal))
        {
            _searchQuery = next;
            RecomputeLayout();
        }
    }

    public void CancelCapture(string message)
    {
        _listeningAction = null;
        _suppressNextReleaseButton = null;
        SetStatus(message, colorKind: 0);
        StateChanged?.Invoke();
    }

    private void OnBindingsChanged(InputBindings _)
    {
        RecomputeLayout();
    }

    private void RecomputeLayout()
    {
        _layout = InputLabelPlacer.ComputeLayout(_bindings, MatchesFilter);
        _filteredGamepadActions.Clear();
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (MatchesFilter(all[i]))
            {
                _filteredGamepadActions.Add(all[i]);
            }
        }
        int maxRows = Math.Max(0, (_filteredGamepadActions.Count + 1) / 2 - 1);
        _gamepadScrollRow = Math.Clamp(_gamepadScrollRow, 0, maxRows);
        StateChanged?.Invoke();
    }

    private bool MatchesFilter(InputActionDescriptor desc)
    {
        if (_activeCategoryFilter >= 0 && (int)desc.Category != _activeCategoryFilter)
        {
            return false;
        }
        if (!string.IsNullOrEmpty(_searchQuery))
        {
            bool matchName = desc.DisplayName.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                || desc.ShortName.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
            bool matchBind = _bindings.GetPrimary(desc.Id).ToShortDisplayString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                || _bindings.GetSecondary(desc.Id).ToShortDisplayString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                || _bindings.GetGamepad(desc.Id).ToShortDisplayString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
            return matchName || matchBind;
        }
        return true;
    }

    private void BeginCapture(InputActionId actionId, int slot)
    {
        var desc = InputActionCatalog.Get(actionId);
        if (!desc.IsRebindable)
        {
            var reservedCode = slot == InputBindings.SlotGamepad ? desc.DefaultGamepad : desc.DefaultPrimary;
            SetStatus($"{desc.DisplayName} ({reservedCode.ToShortDisplayString()}) is system-reserved.", colorKind: 3);
            return;
        }

        _listeningAction = actionId;
        _listeningSlot = slot;
        string prompt = slot == InputBindings.SlotGamepad
            ? $"PRESS BUTTON or TRIGGER for {desc.DisplayName} (GAMEPAD) — Del to unbind, Esc to cancel."
            : $"Press a key or mouse button for {desc.DisplayName} ({SlotLabel(slot)}) — Del to unbind, Esc to cancel.";
        SetStatus(prompt, colorKind: 2);
    }

    private void CompleteCapture(InputBindingCode code)
    {
        if (!_listeningAction.HasValue)
        {
            return;
        }

        var action = _listeningAction.Value;
        int slot = _listeningSlot;
        _listeningAction = null;

        bool applied = _bindings.TryRebind(action, slot, code, out var res, swapOnConflict: false, persist: _persistChanges);
        int colorKind = !applied || res.RejectedReserved ? 3 : (res.Displaced.HasValue ? 2 : 1);
        SetStatus(res.StatusMessage, colorKind);
        RecomputeLayout();
    }

    private void SetStatus(string text, int colorKind)
    {
        _statusText = text;
        _statusColorKind = colorKind;
        StateChanged?.Invoke();
    }

    private void UpdateLivePressHighlight(InputEvent @event)
    {
        if (@event is InputEventKey key)
        {
            var code = GodotInputMapper.ToBindingCode(key).BaseCode;
            if (!code.IsEmpty)
            {
                bool changed = key.Pressed ? _livePressedCodes.Add(code) : _livePressedCodes.Remove(code);
                if (changed)
                {
                    StateChanged?.Invoke();
                }
            }
        }
        else if (@event is InputEventMouseButton mb)
        {
            var code = GodotInputMapper.ToBindingCode(mb).BaseCode;
            if (!code.IsEmpty)
            {
                if (code.Kind == InputDeviceKind.MouseWheel)
                {
                    if (mb.Pressed)
                    {
                        if ((CanonicalMouseWheel)code.Code == CanonicalMouseWheel.Up) _wheelUpFlash = 0.25f;
                        else _wheelDownFlash = 0.25f;
                        StateChanged?.Invoke();
                    }
                }
                else
                {
                    bool changed = mb.Pressed ? _livePressedCodes.Add(code) : _livePressedCodes.Remove(code);
                    if (changed)
                    {
                        StateChanged?.Invoke();
                    }
                }
            }
        }
        else if (@event is InputEventJoypadButton jb)
        {
            var code = GodotInputMapper.ToBindingCode(jb).BaseCode;
            if (!code.IsEmpty)
            {
                bool changed = jb.Pressed ? _livePressedCodes.Add(code) : _livePressedCodes.Remove(code);
                if (changed)
                {
                    StateChanged?.Invoke();
                }
            }
        }
        else if (@event is InputEventJoypadMotion jm)
        {
            if (jm.Axis is JoyAxis.TriggerLeft or JoyAxis.TriggerRight)
            {
                var trigCode = InputBindingCode.FromGamepadAxis(
                    jm.Axis == JoyAxis.TriggerLeft ? CanonicalGamepadAxis.TriggerLeft : CanonicalGamepadAxis.TriggerRight);
                bool pressed = jm.AxisValue >= GodotInputMapper.JoyTriggerPollDeadzone;
                bool changed = pressed ? _livePressedCodes.Add(trigCode) : _livePressedCodes.Remove(trigCode);
                if (changed)
                {
                    StateChanged?.Invoke();
                }
            }
        }
    }

    public bool HandleDiagramPointerInput(InputEvent @event, Rect2 embedRect)
    {
        if (_listeningAction.HasValue || embedRect.Size.X < 40f || embedRect.Size.Y < 40f)
        {
            return false;
        }

        if (_inputMode == ControlsInputMode.Gamepad)
        {
            return HandleGamepadPointerInput(@event, embedRect);
        }

        ComputeUnitTransform(embedRect);

        if (@event is InputEventMouseMotion mm)
        {
            bool inside = embedRect.HasPoint(mm.Position);
            if (!inside && !_dragActive && _hoveredKey is null && _hoveredLabel is null)
            {
                return false;
            }
            _pointerPos = mm.Position;
            if (_dragAction.HasValue && !_dragActive && _pointerPos.DistanceTo(_dragStartPos) > 6f)
            {
                _dragActive = true;
            }
            UpdateHoverFromPos(_pointerPos);
            StateChanged?.Invoke();
            return inside || _dragActive;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (!mb.Pressed && _suppressNextReleaseButton == mb.ButtonIndex)
            {
                _suppressNextReleaseButton = null;
                _diagramPressActive = false;
                _dragAction = null;
                _dragActive = false;
                return true;
            }

            if (mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown or MouseButton.WheelLeft or MouseButton.WheelRight)
            {
                return false;
            }

            bool inside = embedRect.HasPoint(mb.Position);
            if (!inside && !_dragActive && !_diagramPressActive)
            {
                return false;
            }

            _pointerPos = mb.Position;
            UpdateHoverFromPos(_pointerPos);

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    _diagramPressActive = true;
                    _dragStartPos = mb.Position;
                    _dragActive = false;

                    if (_hoveredLabel is { } lbl)
                    {
                        _dragAction = lbl.ActionId;
                        _dragSlot = InputBindings.SlotPrimary;
                    }
                    else if (_hoveredKey is { IsBindable: true } cap &&
                             _layout.PrimaryKeyActions.TryGetValue(cap.KeyId, out var boundAction))
                    {
                        _dragAction = boundAction;
                        _dragSlot = InputBindings.SlotPrimary;
                    }
                    else
                    {
                        _dragAction = null;
                    }
                }
                else
                {
                    if (!_diagramPressActive && !_dragActive)
                    {
                        return false;
                    }
                    _diagramPressActive = false;
                    if (_dragActive && _dragAction.HasValue)
                    {
                        FinishDragAt(mb.Position);
                    }
                    else
                    {
                        _dragAction = null;
                        if (inside)
                        {
                            HandleDiagramClick(mb.Position, InputBindings.SlotPrimary);
                        }
                    }
                }
                StateChanged?.Invoke();
                return true;
            }

            if (mb.ButtonIndex == MouseButton.Right)
            {
                if (mb.Pressed && inside)
                {
                    _diagramPressActive = false;
                    CancelDrag();
                    HandleDiagramClick(mb.Position, InputBindings.SlotSecondary);
                    StateChanged?.Invoke();
                    return true;
                }
                if (!mb.Pressed && inside)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void FinishDragAt(Vector2 screenPos)
    {
        var draggedAction = _dragAction;
        int draggedSlot = _dragSlot;
        CancelDrag();

        if (!draggedAction.HasValue)
        {
            return;
        }

        var targetKey = FindKeyAtPixel(screenPos);
        if (targetKey is not { IsBindable: true } cap || cap.BindingCode.IsEmpty)
        {
            return;
        }

        bool applied = _bindings.TryRebind(
            draggedAction.Value,
            draggedSlot,
            cap.BindingCode,
            out var res,
            swapOnConflict: true,
            persist: _persistChanges);

        int colorKind = !applied || res.RejectedReserved ? 3 : (res.Displaced.HasValue ? 2 : 1);
        SetStatus(res.StatusMessage, colorKind);
        RecomputeLayout();
    }

    private void CancelDrag()
    {
        _dragAction = null;
        _dragActive = false;
        StateChanged?.Invoke();
    }

    private void HandleDiagramClick(Vector2 screenPos, int slot)
    {
        if (FindLabelAtPixel(screenPos) is { } lbl)
        {
            BeginCapture(lbl.ActionId, slot);
            return;
        }

        if (FindKeyAtPixel(screenPos) is { IsBindable: true } cap)
        {
            if (_layout.PrimaryKeyActions.TryGetValue(cap.KeyId, out var boundAction))
            {
                BeginCapture(boundAction, slot);
            }
            else
            {
                SetStatus(
                    $"{cap.BindingCode.ToShortDisplayString()} is unbound — click an action badge or drag one onto {cap.BindingCode.ToShortDisplayString()}.",
                    colorKind: 0);
            }
        }
    }

    private void UpdateHoverFromPos(Vector2 screenPos)
    {
        _hoveredLabel = _dragActive ? null : FindLabelAtPixel(screenPos);
        _hoveredKey = _hoveredLabel is null ? FindKeyAtPixel(screenPos) : null;
    }

    private PlacedActionLabel? FindLabelAtPixel(Vector2 px)
    {
        if (_layout is null) return null;
        var labels = _layout.PlacedLabels;
        for (int i = labels.Count - 1; i >= 0; i--)
        {
            var r = UnitRectToPx(labels[i].LabelRect);
            if (r.HasPoint(px))
            {
                return labels[i];
            }
        }
        return null;
    }

    private KeyCapDef? FindKeyAtPixel(Vector2 px)
    {
        var all = Ansi104KeyboardLayout.AllButtons;
        for (int i = 0; i < all.Count; i++)
        {
            var cap = all[i];
            var r = UnitRectToPx(cap.X, cap.Y, cap.Width, cap.Height, insetPx: 1.5f);
            if (r.HasPoint(px))
            {
                return cap;
            }
        }
        return null;
    }

    private void ComputeUnitTransform(Rect2 rect)
    {
        _lastDiagramRect = rect;
        Vector2 size = rect.Size;
        if (size.X < 40f || size.Y < 40f)
        {
            return;
        }

        float spanW = InputLabelPlacer.CanvasMaxX - InputLabelPlacer.CanvasMinX;
        float spanH = InputLabelPlacer.CanvasMaxY - InputLabelPlacer.CanvasMinY;
        _unitScale = MathF.Min((size.X - 24f) / spanW, (size.Y - 20f) / spanH);

        float usedW = spanW * _unitScale;
        float usedH = spanH * _unitScale;
        float leftPx = rect.Position.X + (size.X - usedW) * 0.5f;
        float topPx = rect.Position.Y + (size.Y - usedH) * 0.5f;

        _originPx = new Vector2(
            leftPx - InputLabelPlacer.CanvasMinX * _unitScale,
            topPx - InputLabelPlacer.CanvasMinY * _unitScale);
    }

    private Vector2 UnitPointToPx(float ux, float uy) =>
        new(_originPx.X + ux * _unitScale, _originPx.Y + uy * _unitScale);

    private Rect2 UnitRectToPx(LayoutRect r) =>
        UnitRectToPx(r.X, r.Y, r.Width, r.Height, insetPx: 0f);

    private Rect2 UnitRectToPx(float ux, float uy, float uw, float uh, float insetPx) =>
        new(
            _originPx.X + ux * _unitScale + insetPx,
            _originPx.Y + uy * _unitScale + insetPx,
            MathF.Max(4f, uw * _unitScale - insetPx * 2f),
            MathF.Max(4f, uh * _unitScale - insetPx * 2f));

    public void RenderEmbed(Rect2 embedRect, HbGpuCanvas canvas, uint clipMin, uint clipMax)
    {
        if (_layout is null || embedRect.Size.X < 40f || embedRect.Size.Y < 40f)
        {
            _lastDiagramRect = embedRect;
            return;
        }

        if (_inputMode == ControlsInputMode.Gamepad)
        {
            RenderGamepadEmbed(embedRect, canvas, clipMin, clipMax);
            return;
        }

        ComputeUnitTransform(embedRect);
        float u = _unitScale;

        Color borderBase = ToColor(ImperialThingPalette.BorderCol);
        Color bgInner = ToColor(ImperialThingPalette.BgInner);
        Color bgHover = ToColor(ImperialThingPalette.BgHover);
        Color textLight = ToColor(ImperialThingPalette.TextLight);
        Color textMuted = ToColor(ImperialThingPalette.TextMuted);
        Color cyanCol = ToColor(ImperialThingPalette.CyanCol);
        Color goldCol = ToColor(ImperialThingPalette.GoldCol);

        // 0. Diagram container backdrop & 1px frame
        canvas.DrawRectFilled(
            embedRect.Position.X, embedRect.Position.Y, embedRect.Size.X, embedRect.Size.Y,
            new Color(0.055f, 0.065f, 0.055f, 0.96f), clipMin, clipMax);
        canvas.DrawRectOutline(
            embedRect.Position.X, embedRect.Position.Y, embedRect.Size.X, embedRect.Size.Y,
            1f, borderBase, clipMin, clipMax);

        // 1. Mouse chassis silhouette behind mouse buttons
        var mouseBodyRect = UnitRectToPx(
            Ansi104KeyboardLayout.MouseBodyX - 0.12f,
            Ansi104KeyboardLayout.MouseBodyY - 0.12f,
            Ansi104KeyboardLayout.MouseBodyWidth + 0.24f,
            Ansi104KeyboardLayout.MouseBodyHeight + 0.24f,
            insetPx: 0f);
        canvas.DrawRectFilled(
            mouseBodyRect.Position.X, mouseBodyRect.Position.Y, mouseBodyRect.Size.X, mouseBodyRect.Size.Y,
            new Color(0.09f, 0.11f, 0.09f, 0.90f), clipMin, clipMax);
        canvas.DrawRectOutline(
            mouseBodyRect.Position.X, mouseBodyRect.Position.Y, mouseBodyRect.Size.X, mouseBodyRect.Size.Y,
            1.5f, borderBase, clipMin, clipMax);

        float mouseLabelSize = Math.Clamp(MathF.Floor(u * 0.36f), 8f, 12f);
        float mouseW = canvas.MeasureTextWidth("MOUSE", mouseLabelSize, wght: 450f);
        float mouseX = mouseBodyRect.Position.X + (mouseBodyRect.Size.X - mouseW) * 0.5f;
        canvas.DrawText("MOUSE", mouseX, mouseBodyRect.End.Y - 10f, mouseLabelSize, textMuted, wght: 450f,
            clipMinPacked: clipMin, clipMaxPacked: clipMax);

        // 2. Draw all 104 keys + 5 mouse buttons + 2 scroll wheel pills
        var all = Ansi104KeyboardLayout.AllButtons;
        for (int i = 0; i < all.Count; i++)
        {
            var cap = all[i];
            Rect2 rect = UnitRectToPx(cap.X, cap.Y, cap.Width, cap.Height, insetPx: Math.Clamp(u * 0.055f, 1.0f, 2.2f));

            bool isPressed = !cap.BindingCode.IsEmpty && (
                _livePressedCodes.Contains(cap.BindingCode) ||
                (cap.BindingCode == InputBindingCode.FromWheel(CanonicalMouseWheel.Up) && _wheelUpFlash > 0f) ||
                (cap.BindingCode == InputBindingCode.FromWheel(CanonicalMouseWheel.Down) && _wheelDownFlash > 0f));

            bool isHovered = _hoveredKey is { } hk && hk.KeyId == cap.KeyId;
            bool isBound = _layout.KeyAccentColors.TryGetValue(cap.KeyId, out var rgb);

            Color accent = isBound ? new Color(rgb.R, rgb.G, rgb.B, 1f) : borderBase;
            Color fillCol;
            Color borderCol;
            Color textCol;
            float borderW = 1.2f;

            if (!cap.IsBindable)
            {
                fillCol = new Color(0.07f, 0.08f, 0.07f, 0.70f);
                borderCol = new Color(borderBase.R, borderBase.G, borderBase.B, 0.40f);
                textCol = new Color(textMuted.R, textMuted.G, textMuted.B, 0.35f);
            }
            else if (isPressed)
            {
                fillCol = new Color(0.92f, 0.78f, 0.25f, 0.55f);
                borderCol = Colors.White;
                textCol = Colors.White;
                borderW = 2.2f;
            }
            else if (_dragActive && isHovered)
            {
                fillCol = new Color(cyanCol.R, cyanCol.G, cyanCol.B, 0.32f);
                borderCol = cyanCol;
                textCol = Colors.White;
                borderW = 2.2f;
            }
            else if (isBound)
            {
                fillCol = new Color(
                    accent.R * 0.24f + bgInner.R * 0.76f,
                    accent.G * 0.24f + bgInner.G * 0.76f,
                    accent.B * 0.24f + bgInner.B * 0.76f,
                    0.96f);
                borderCol = isHovered ? Colors.White : accent;
                textCol = accent;
                borderW = isHovered ? 2.0f : 1.5f;
            }
            else
            {
                fillCol = isHovered ? bgHover : bgInner;
                borderCol = isHovered ? cyanCol : new Color(borderBase.R, borderBase.G, borderBase.B, 0.75f);
                textCol = isHovered ? textLight : textMuted;
            }

            canvas.DrawRectFilled(rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y, fillCol, clipMin, clipMax);
            canvas.DrawRectOutline(rect.Position.X, rect.Position.Y, rect.Size.X, rect.Size.Y, borderW, borderCol, clipMin, clipMax);

            if (!string.IsNullOrEmpty(cap.AltLabel))
            {
                float altSize = Math.Clamp(MathF.Floor(u * 0.28f), 7f, 10f);
                canvas.DrawText(
                    cap.AltLabel,
                    rect.Position.X + 3f,
                    rect.Position.Y + altSize + 1f,
                    altSize,
                    new Color(textCol.R, textCol.G, textCol.B, 0.75f),
                    wght: 450f,
                    clipMinPacked: clipMin,
                    clipMaxPacked: clipMax);
            }

            if (!string.IsNullOrEmpty(cap.MainLabel))
            {
                float maxCapW = MathF.Max(4f, rect.Size.X - 3f);
                float mainSize = (cap.Width < 0.95f || cap.MainLabel.Length > 4)
                    ? Math.Clamp(MathF.Floor(u * 0.30f), 7f, 10f)
                    : Math.Clamp(MathF.Floor(u * 0.36f), 8f, 12f);

                float textW = canvas.MeasureTextWidth(cap.MainLabel, mainSize, wght: 450f);
                while (mainSize > 6f && textW > maxCapW)
                {
                    mainSize -= 1f;
                    textW = canvas.MeasureTextWidth(cap.MainLabel, mainSize, wght: 450f);
                }

                float baselineY = string.IsNullOrEmpty(cap.AltLabel)
                    ? rect.Position.Y + rect.Size.Y * 0.5f + mainSize * 0.36f
                    : rect.End.Y - 3f;
                float textX = rect.Position.X + MathF.Max(1.5f, (rect.Size.X - textW) * 0.5f);
                canvas.DrawText(
                    cap.MainLabel,
                    textX,
                    baselineY,
                    mainSize,
                    textCol,
                    wght: 450f,
                    clipMinPacked: clipMin,
                    clipMaxPacked: clipMax);
            }
        }

        // 3a. Draw ALL leader lines first so no line ever paints over a callout badge
        float labelFontSize = Math.Clamp(MathF.Floor(u * 0.31f), 8f, 11f);
        var labels = _layout.PlacedLabels;
        for (int i = 0; i < labels.Count; i++)
        {
            var lbl = labels[i];
            var accent = new Color(lbl.AccentColor.R, lbl.AccentColor.G, lbl.AccentColor.B, 1f);
            bool hovered = _hoveredLabel is { } hl && hl.ActionId == lbl.ActionId;
            bool listening = _listeningAction == lbl.ActionId;

            Vector2 pStart = UnitPointToPx(lbl.LineStartX, lbl.LineStartY);
            Vector2 pEnd = UnitPointToPx(lbl.LineEndX, lbl.LineEndY);

            Color lineCol = listening ? goldCol : new Color(accent.R, accent.G, accent.B, hovered ? 1f : 0.78f);
            canvas.DrawLineSegment(pStart.X, pStart.Y, pEnd.X, pEnd.Y, hovered || listening ? 2.0f : 1.3f, lineCol, clipMin, clipMax);
            canvas.DrawCircleFilled(pStart.X, pStart.Y, 2.3f, lineCol, clipMin, clipMax);
        }

        // 3b. Draw ALL floating action callout badges on top of leader lines
        for (int i = 0; i < labels.Count; i++)
        {
            var lbl = labels[i];
            var accent = new Color(lbl.AccentColor.R, lbl.AccentColor.G, lbl.AccentColor.B, 1f);
            bool hovered = _hoveredLabel is { } hl && hl.ActionId == lbl.ActionId;
            bool listening = _listeningAction == lbl.ActionId;

            Rect2 boxRect = UnitRectToPx(lbl.LabelRect);
            Color boxBg = listening
                ? new Color(0.28f, 0.21f, 0.06f, 0.98f)
                : new Color(0.07f, 0.085f, 0.07f, hovered ? 0.99f : 0.96f);
            Color boxBorder = listening ? goldCol : (hovered ? Colors.White : accent);

            canvas.DrawRectFilled(boxRect.Position.X, boxRect.Position.Y, boxRect.Size.X, boxRect.Size.Y, boxBg, clipMin, clipMax);
            canvas.DrawRectOutline(boxRect.Position.X, boxRect.Position.Y, boxRect.Size.X, boxRect.Size.Y, listening || hovered ? 1.8f : 1.2f, boxBorder, clipMin, clipMax);
            canvas.DrawRectFilled(boxRect.Position.X, boxRect.Position.Y, 3f, boxRect.Size.Y, boxBorder, clipMin, clipMax);

            HbGpuCommandWriter.PackClipRect(
                MathF.Max(embedRect.Position.X, boxRect.Position.X + 4f),
                MathF.Max(embedRect.Position.Y, boxRect.Position.Y),
                MathF.Max(1f, boxRect.Size.X - 6f),
                boxRect.Size.Y,
                out uint badgeClipMin,
                out uint badgeClipMax);
            canvas.DrawText(
                lbl.DisplayText,
                boxRect.Position.X + 5f,
                boxRect.Position.Y + boxRect.Size.Y * 0.5f + labelFontSize * 0.34f,
                labelFontSize,
                listening ? Colors.White : accent,
                wght: 600f,
                clipMinPacked: badgeClipMin,
                clipMaxPacked: badgeClipMax);
        }

        // 4. Drag ghost badge under pointer
        if (_dragActive && _dragAction is { } dragId)
        {
            var desc = InputActionCatalog.Get(dragId);
            Vector2 ghostPos = _pointerPos + new Vector2(12f, -14f);
            Rect2 ghostRect = new(ghostPos, new Vector2(118f, 24f));
            canvas.DrawRectFilled(ghostRect.Position.X, ghostRect.Position.Y, ghostRect.Size.X, ghostRect.Size.Y,
                new Color(0.08f, 0.14f, 0.16f, 0.95f), clipMin, clipMax);
            canvas.DrawRectOutline(ghostRect.Position.X, ghostRect.Position.Y, ghostRect.Size.X, ghostRect.Size.Y,
                1.8f, cyanCol, clipMin, clipMax);
            canvas.DrawText(
                $"{desc.ShortName} -> KEY",
                ghostRect.Position.X + 6f,
                ghostRect.Position.Y + 16f,
                11f,
                Colors.White,
                wght: 600f,
                clipMinPacked: clipMin,
                clipMaxPacked: clipMax);
        }
    }

    private bool HandleGamepadPointerInput(InputEvent @event, Rect2 embedRect)
    {
        _lastDiagramRect = embedRect;
        RebuildGamepadLayoutRects(embedRect);

        if (@event is InputEventMouseMotion mm)
        {
            bool inside = embedRect.HasPoint(mm.Position);
            if (!inside && !_hoveredGamepadAction.HasValue && _hoveredGamepadControl.IsEmpty)
            {
                return false;
            }
            _pointerPos = mm.Position;
            UpdateGamepadHover(mm.Position);
            StateChanged?.Invoke();
            return inside;
        }

        if (@event is InputEventMouseButton mb)
        {
            bool inside = embedRect.HasPoint(mb.Position);
            if (!inside)
            {
                return false;
            }

            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                if (_gamepadScrollRow > 0)
                {
                    _gamepadScrollRow--;
                    StateChanged?.Invoke();
                }
                return true;
            }
            if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                int visibleRows = ComputeGamepadVisibleRows(embedRect);
                int totalRows = (_filteredGamepadActions.Count + 1) / 2;
                int maxScroll = Math.Max(0, totalRows - visibleRows);
                if (_gamepadScrollRow < maxScroll)
                {
                    _gamepadScrollRow++;
                    StateChanged?.Invoke();
                }
                return true;
            }

            if (!mb.Pressed)
            {
                return true;
            }

            UpdateGamepadHover(mb.Position);

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (_hoveredGamepadAction is { } rowAction)
                {
                    BeginCapture(rowAction, InputBindings.SlotGamepad);
                    return true;
                }
                if (!_hoveredGamepadControl.IsEmpty)
                {
                    if (TryFindActionForGamepadCode(_hoveredGamepadControl, out var boundAction))
                    {
                        BeginCapture(boundAction, InputBindings.SlotGamepad);
                    }
                    else
                    {
                        SetStatus($"{_hoveredGamepadControl.ToShortDisplayString()} is unbound — click any action on the right to assign it.", colorKind: 0);
                    }
                    return true;
                }
                return true;
            }

            if (mb.ButtonIndex == MouseButton.Right)
            {
                if (_hoveredGamepadAction is { } rowAction)
                {
                    bool unbound = _bindings.Unbind(rowAction, InputBindings.SlotGamepad, persist: _persistChanges);
                    var desc = InputActionCatalog.Get(rowAction);
                    SetStatus(
                        unbound ? $"Unbound {desc.DisplayName} (GAMEPAD)." : $"{desc.DisplayName} (GAMEPAD) is already unbound.",
                        colorKind: 2);
                    return true;
                }
                return true;
            }
        }

        return false;
    }

    private void UpdateGamepadHover(Vector2 pos)
    {
        _hoveredGamepadAction = null;
        _hoveredGamepadControl = InputBindingCode.None;
        for (int i = 0; i < _gamepadRowRects.Count; i++)
        {
            if (_gamepadRowRects[i].Rect.HasPoint(pos))
            {
                _hoveredGamepadAction = _gamepadRowRects[i].ActionId;
                return;
            }
        }
        for (int i = 0; i < _gamepadDiagramRects.Count; i++)
        {
            if (_gamepadDiagramRects[i].Rect.HasPoint(pos))
            {
                _hoveredGamepadControl = _gamepadDiagramRects[i].Code;
                return;
            }
        }
    }

    private bool TryFindActionForGamepadCode(InputBindingCode code, out InputActionId actionId)
    {
        var all = InputActionCatalog.All;
        for (int i = 0; i < all.Count; i++)
        {
            if (_bindings.GetGamepad(all[i].Id) == code)
            {
                actionId = all[i].Id;
                return true;
            }
        }
        actionId = default;
        return false;
    }

    private static int ComputeGamepadVisibleRows(Rect2 embedRect)
    {
        float availH = MathF.Max(26f, embedRect.Size.Y - 30f);
        return Math.Max(1, (int)MathF.Floor(availH / 26f));
    }

    private void RebuildGamepadLayoutRects(Rect2 embedRect)
    {
        _gamepadDiagramRects.Clear();
        _gamepadRowRects.Clear();

        float leftW = MathF.Floor(embedRect.Size.X * 0.41f);
        Rect2 diagArea = new(embedRect.Position.X + 8f, embedRect.Position.Y + 8f, leftW - 14f, embedRect.Size.Y - 16f);
        float dx = diagArea.Position.X;
        float dy = diagArea.Position.Y;
        float dw = diagArea.Size.X;
        float dh = diagArea.Size.Y;

        // Top triggers & bumpers
        float trigW = MathF.Min(72f, dw * 0.21f);
        float trigH = 22f;
        float bumpY = dy + 28f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerLeft), "LT", new Rect2(dx + 16f, dy + 2f, trigW, trigH)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadAxis(CanonicalGamepadAxis.TriggerRight), "RT", new Rect2(dx + dw - 16f - trigW, dy + 2f, trigW, trigH)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftBumper), "LB", new Rect2(dx + 16f, bumpY, trigW, trigH)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightBumper), "RB", new Rect2(dx + dw - 16f - trigW, bumpY, trigW, trigH)));

        // Center system buttons
        float midX = dx + dw * 0.5f;
        float sysY = dy + dh * 0.42f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Back), "BACK", new Rect2(midX - 50f, sysY, 44f, 22f)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start), "START", new Rect2(midX + 6f, sysY, 46f, 22f)));

        // Left stick (L3)
        float lsCx = dx + dw * 0.22f;
        float lsCy = dy + dh * 0.40f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.LeftStick), "L3", new Rect2(lsCx - 24f, lsCy - 16f, 48f, 32f)));

        // D-Pad cross (lower left)
        float dpCx = dx + dw * 0.30f;
        float dpCy = dy + dh * 0.74f;
        float dpBtn = 22f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadUp), "D-UP", new Rect2(dpCx - dpBtn * 0.5f, dpCy - dpBtn - 4f, dpBtn, dpBtn)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadDown), "D-DN", new Rect2(dpCx - dpBtn * 0.5f, dpCy + 4f, dpBtn, dpBtn)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadLeft), "D-LT", new Rect2(dpCx - dpBtn - 12f, dpCy - dpBtn * 0.5f, dpBtn, dpBtn)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.DpadRight), "D-RT", new Rect2(dpCx + 12f, dpCy - dpBtn * 0.5f, dpBtn, dpBtn)));

        // Face button diamond (upper right)
        float fbCx = dx + dw * 0.78f;
        float fbCy = dy + dh * 0.42f;
        float fbSz = 24f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Y), "Y", new Rect2(fbCx - fbSz * 0.5f, fbCy - fbSz - 4f, fbSz, fbSz)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.A), "A", new Rect2(fbCx - fbSz * 0.5f, fbCy + 4f, fbSz, fbSz)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.X), "X", new Rect2(fbCx - fbSz - 10f, fbCy - fbSz * 0.5f, fbSz, fbSz)));
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.B), "B", new Rect2(fbCx + 10f, fbCy - fbSz * 0.5f, fbSz, fbSz)));

        // Right stick (R3)
        float rsCx = dx + dw * 0.68f;
        float rsCy = dy + dh * 0.74f;
        _gamepadDiagramRects.Add((InputBindingCode.FromGamepadButton(CanonicalGamepadButton.RightStick), "R3", new Rect2(rsCx - 24f, rsCy - 16f, 48f, 32f)));

        // Right panel: 2-column scrollable bindings list
        float listX = embedRect.Position.X + leftW + 4f;
        float listY = embedRect.Position.Y + 24f;
        float listW = embedRect.Size.X - leftW - 14f;
        int visibleRows = ComputeGamepadVisibleRows(embedRect);
        int totalRows = (_filteredGamepadActions.Count + 1) / 2;
        int maxScroll = Math.Max(0, totalRows - visibleRows);
        _gamepadScrollRow = Math.Clamp(_gamepadScrollRow, 0, maxScroll);

        float colGap = 8f;
        float colW = MathF.Floor((listW - colGap) * 0.5f);
        float rowH = 24f;
        float rowStep = 26f;

        for (int r = 0; r < visibleRows; r++)
        {
            int logicalRow = _gamepadScrollRow + r;
            for (int c = 0; c < 2; c++)
            {
                int idx = logicalRow * 2 + c;
                if (idx >= _filteredGamepadActions.Count)
                {
                    break;
                }
                float rx = listX + c * (colW + colGap);
                float ry = listY + r * rowStep;
                _gamepadRowRects.Add((_filteredGamepadActions[idx].Id, new Rect2(rx, ry, colW, rowH)));
            }
        }
    }

    private void RenderGamepadEmbed(Rect2 embedRect, HbGpuCanvas canvas, uint clipMin, uint clipMax)
    {
        _lastDiagramRect = embedRect;
        RebuildGamepadLayoutRects(embedRect);

        Color borderBase = ToColor(ImperialThingPalette.BorderCol);
        Color bgInner = ToColor(ImperialThingPalette.BgInner);
        Color bgHover = ToColor(ImperialThingPalette.BgHover);
        Color textLight = ToColor(ImperialThingPalette.TextLight);
        Color textMuted = ToColor(ImperialThingPalette.TextMuted);
        Color cyanCol = ToColor(ImperialThingPalette.CyanCol);
        Color goldCol = ToColor(ImperialThingPalette.GoldCol);
        Color orangeCol = ToColor(ImperialThingPalette.OrangeCol);

        // Backdrop
        canvas.DrawRectFilled(
            embedRect.Position.X, embedRect.Position.Y, embedRect.Size.X, embedRect.Size.Y,
            new Color(0.055f, 0.065f, 0.055f, 0.96f), clipMin, clipMax);
        canvas.DrawRectOutline(
            embedRect.Position.X, embedRect.Position.Y, embedRect.Size.X, embedRect.Size.Y,
            1f, borderBase, clipMin, clipMax);

        float leftW = MathF.Floor(embedRect.Size.X * 0.41f);
        float divX = embedRect.Position.X + leftW - 2f;
        canvas.DrawRectFilled(divX, embedRect.Position.Y + 6f, 1f, embedRect.Size.Y - 12f, borderBase, clipMin, clipMax);

        // Left: controller chassis silhouette
        Rect2 bodyRect = new(embedRect.Position.X + 16f, embedRect.Position.Y + 62f, leftW - 36f, embedRect.Size.Y - 82f);
        canvas.DrawRectFilled(bodyRect.Position.X, bodyRect.Position.Y, bodyRect.Size.X, bodyRect.Size.Y,
            new Color(0.085f, 0.105f, 0.085f, 0.92f), clipMin, clipMax);
        canvas.DrawRectOutline(bodyRect.Position.X, bodyRect.Position.Y, bodyRect.Size.X, bodyRect.Size.Y,
            1.5f, borderBase, clipMin, clipMax);

        // Stick captions
        canvas.DrawText("LS: DRIVE", bodyRect.Position.X + 10f, bodyRect.End.Y - 6f, 8.5f, textMuted, wght: 500f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
        string rsLbl = "RS: AIM";
        float rsW = canvas.MeasureTextWidth(rsLbl, 8.5f, wght: 500f);
        canvas.DrawText(rsLbl, bodyRect.End.X - rsW - 10f, bodyRect.End.Y - 6f, 8.5f, textMuted, wght: 500f, clipMinPacked: clipMin, clipMaxPacked: clipMax);

        // Draw controller buttons
        for (int i = 0; i < _gamepadDiagramRects.Count; i++)
        {
            var (code, shortBadge, r) = _gamepadDiagramRects[i];
            bool isBound = TryFindActionForGamepadCode(code, out var boundAction);
            bool isPressed = _livePressedCodes.Contains(code);
            bool isHovered = _hoveredGamepadControl == code || (isBound && _hoveredGamepadAction == boundAction);
            bool isCapturing = isBound && _listeningAction == boundAction && _listeningSlot == InputBindings.SlotGamepad;

            Color fillCol = bgInner;
            Color strokeCol = borderBase;
            Color txtCol = textMuted;
            float strokeW = 1.2f;

            if (isPressed)
            {
                fillCol = new Color(0.92f, 0.78f, 0.25f, 0.55f);
                strokeCol = Colors.White;
                txtCol = Colors.White;
                strokeW = 2.0f;
            }
            else if (isCapturing)
            {
                fillCol = new Color(0.30f, 0.22f, 0.06f, 0.96f);
                strokeCol = goldCol;
                txtCol = goldCol;
                strokeW = 2.0f;
            }
            else if (isBound)
            {
                Color accent = code == InputBindingCode.FromGamepadButton(CanonicalGamepadButton.Start) ? orangeCol : cyanCol;
                fillCol = isHovered
                    ? new Color(accent.R * 0.30f + bgInner.R * 0.70f, accent.G * 0.30f + bgInner.G * 0.70f, accent.B * 0.30f + bgInner.B * 0.70f, 0.96f)
                    : new Color(accent.R * 0.18f + bgInner.R * 0.82f, accent.G * 0.18f + bgInner.G * 0.82f, accent.B * 0.18f + bgInner.B * 0.82f, 0.96f);
                strokeCol = isHovered ? Colors.White : accent;
                txtCol = isHovered ? Colors.White : accent;
                strokeW = isHovered ? 1.8f : 1.4f;
            }
            else if (isHovered)
            {
                fillCol = bgHover;
                strokeCol = cyanCol;
                txtCol = textLight;
            }

            canvas.DrawRectFilled(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y, fillCol, clipMin, clipMax);
            canvas.DrawRectOutline(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y, strokeW, strokeCol, clipMin, clipMax);

            float fSize = r.Size.X < 28f ? 8f : 9.5f;
            float tw = canvas.MeasureTextWidth(shortBadge, fSize, wght: 600f);
            float tx = r.Position.X + MathF.Max(1f, (r.Size.X - tw) * 0.5f);
            float ty = r.Position.Y + r.Size.Y * 0.5f + fSize * 0.35f;
            canvas.DrawText(shortBadge, tx, ty, fSize, txtCol, wght: 600f, clipMinPacked: clipMin, clipMaxPacked: clipMax);
        }

        // Right: header + 2-column action bindings grid
        float listX = embedRect.Position.X + leftW + 4f;
        int visibleRows = ComputeGamepadVisibleRows(embedRect);
        int totalRows = (_filteredGamepadActions.Count + 1) / 2;
        string headerTxt = totalRows > visibleRows
            ? $"GAMEPAD BINDINGS ({_filteredGamepadActions.Count}) — SCROLL WHEEL FOR MORE"
            : $"GAMEPAD BINDINGS ({_filteredGamepadActions.Count}) — CLICK TO REBIND";
        canvas.DrawText(headerTxt, listX, embedRect.Position.Y + 17f, 9.5f, goldCol, wght: 600f, clipMinPacked: clipMin, clipMaxPacked: clipMax);

        for (int i = 0; i < _gamepadRowRects.Count; i++)
        {
            var (actionId, r) = _gamepadRowRects[i];
            var desc = InputActionCatalog.Get(actionId);
            var gpCode = _bindings.GetGamepad(actionId);
            bool hovered = _hoveredGamepadAction == actionId || (!gpCode.IsEmpty && _hoveredGamepadControl == gpCode);
            bool listening = _listeningAction == actionId && _listeningSlot == InputBindings.SlotGamepad;
            bool pressed = !gpCode.IsEmpty && _livePressedCodes.Contains(gpCode);

            Color rowBg = listening
                ? new Color(0.28f, 0.20f, 0.05f, 0.96f)
                : (hovered ? bgHover : new Color(0.08f, 0.095f, 0.08f, 0.92f));
            Color rowBorder = listening ? goldCol : (pressed ? Colors.White : (hovered ? cyanCol : new Color(borderBase.R, borderBase.G, borderBase.B, 0.65f)));

            canvas.DrawRectFilled(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y, rowBg, clipMin, clipMax);
            canvas.DrawRectOutline(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y, listening || hovered ? 1.5f : 1.0f, rowBorder, clipMin, clipMax);

            // Badge pill on right
            string badgeTxt = listening ? "PRESS BUTTON..." : (gpCode.IsEmpty ? "---" : gpCode.ToShortDisplayString());
            float badgeW = listening ? 96f : 68f;
            Rect2 badgeRect = new(r.End.X - badgeW - 3f, r.Position.Y + 3f, badgeW, r.Size.Y - 6f);
            Color badgeFill = listening
                ? new Color(0.45f, 0.33f, 0.08f, 0.98f)
                : (!gpCode.IsEmpty ? new Color(0.09f, 0.22f, 0.24f, 0.95f) : new Color(0.06f, 0.07f, 0.06f, 0.85f));
            Color badgeBorder = listening ? goldCol : (!gpCode.IsEmpty ? cyanCol : borderBase);
            Color badgeTextCol = listening ? Colors.White : (!gpCode.IsEmpty ? cyanCol : textMuted);

            canvas.DrawRectFilled(badgeRect.Position.X, badgeRect.Position.Y, badgeRect.Size.X, badgeRect.Size.Y, badgeFill, clipMin, clipMax);
            canvas.DrawRectOutline(badgeRect.Position.X, badgeRect.Position.Y, badgeRect.Size.X, badgeRect.Size.Y, 1.0f, badgeBorder, clipMin, clipMax);

            float badgeFont = listening ? 8.5f : 9.5f;
            float btw = canvas.MeasureTextWidth(badgeTxt, badgeFont, wght: 600f);
            canvas.DrawText(
                badgeTxt,
                badgeRect.Position.X + MathF.Max(2f, (badgeRect.Size.X - btw) * 0.5f),
                badgeRect.Position.Y + badgeRect.Size.Y * 0.5f + badgeFont * 0.34f,
                badgeFont,
                badgeTextCol,
                wght: 600f,
                clipMinPacked: clipMin,
                clipMaxPacked: clipMax);

            // Action name on left (clipped before badge)
            float nameMaxW = MathF.Max(20f, badgeRect.Position.X - r.Position.X - 10f);
            HbGpuCommandWriter.PackClipRect(
                MathF.Max(embedRect.Position.X, r.Position.X + 4f),
                MathF.Max(embedRect.Position.Y, r.Position.Y),
                nameMaxW,
                r.Size.Y,
                out uint nameClipMin,
                out uint nameClipMax);
            canvas.DrawText(
                desc.DisplayName,
                r.Position.X + 6f,
                r.Position.Y + r.Size.Y * 0.5f + 3.4f,
                10f,
                !desc.IsRebindable ? orangeCol : (hovered || listening ? Colors.White : textLight),
                wght: 500f,
                clipMinPacked: nameClipMin,
                clipMaxPacked: nameClipMax);
        }
    }

    private static Color ToColor(Rgba c) =>
        new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    private static string SlotLabel(int slot) => slot switch
    {
        InputBindings.SlotPrimary => "PRIMARY",
        InputBindings.SlotSecondary => "SECONDARY",
        InputBindings.SlotGamepad => "GAMEPAD",
        _ => "SLOT"
    };
}
