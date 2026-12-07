using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.HbGpu;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Aetheria-inspired visual ANSI-104 keyboard + 5-button mouse input configurator.
/// Supports live key-press highlighting, rainbow HSV action color-coding, collision-free
/// floating callouts with angled leader lines, category filtering, search, dual click-to-capture
/// and drag-and-drop rebinding, conflict displacement feedback, and reset-to-defaults —
/// rendered directly onto the shared Thing <see cref="HbGpuCanvas"/> inside <see cref="EmbedNode"/>.
/// </summary>
public sealed class ControlsInputPane : IDisposable
{
    public const int MaxUnassignedChips = SettingsSurfaceBuilder.MaxUnassignedChips;

    private readonly InputBindings _bindings;
    private readonly bool _persistChanges;

    private int _activeCategoryFilter = -1; // -1 = ALL, 0..3 = InputActionCategory
    private string _searchQuery = string.Empty;
    private InputLabelLayoutResult _layout = null!;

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

    private string _statusText = "Click any key or callout badge to rebind (Right-click for Secondary)  •  Drag badge or key to assign";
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
    public int ActiveCategoryFilter => _activeCategoryFilter;
    public string SearchQuery => _searchQuery;
    public string StatusText => _statusText;
    public int StatusColorKind => _statusColorKind;
    public int ActivePlacedLabelCount => _layout?.PlacedLabels.Count ?? 0;
    public int UnassignedActionCount => _layout?.UnassignedActions.Count ?? 0;
    public Vector2 DiagramSize => _lastDiagramRect.Size;

    public string GetUnassignedSummaryText()
    {
        if (_layout.UnassignedActions.Count == 0)
        {
            return _activeCategoryFilter < 0 && string.IsNullOrEmpty(_searchQuery)
                ? $"All {InputActionCatalog.All.Count} actions bound  •  Click key/badge or drag-and-drop to rebind"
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

            var code = GodotInputMapper.ToBindingCode(mb);
            if (!code.IsEmpty)
            {
                _suppressNextReleaseButton = mb.ButtonIndex;
                _diagramPressActive = false;
                CompleteCapture(code);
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
        SetStatus("All controls reset to Option A defaults.", colorKind: 1);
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
                || _bindings.GetSecondary(desc.Id).ToShortDisplayString().Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
            return matchName || matchBind;
        }
        return true;
    }

    private void BeginCapture(InputActionId actionId, int slot)
    {
        var desc = InputActionCatalog.Get(actionId);
        if (!desc.IsRebindable)
        {
            SetStatus($"{desc.DisplayName} ({desc.DefaultPrimary.ToShortDisplayString()}) is system-reserved.", colorKind: 3);
            return;
        }

        _listeningAction = actionId;
        _listeningSlot = slot;
        SetStatus(
            $"LISTENING FOR {desc.DisplayName.ToUpperInvariant()} ({SlotLabel(slot)})  •  PRESS ANY KEY / MOUSE BUTTON  •  DEL UNBIND  •  ESC CANCEL",
            colorKind: 2);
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
    }

    public bool HandleDiagramPointerInput(InputEvent @event, Rect2 embedRect)
    {
        if (_listeningAction.HasValue || embedRect.Size.X < 40f || embedRect.Size.Y < 40f)
        {
            return false;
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

    private static Color ToColor(Rgba c) =>
        new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    private static string SlotLabel(int slot) => slot == InputBindings.SlotPrimary ? "PRIMARY" : "SECONDARY";
}
