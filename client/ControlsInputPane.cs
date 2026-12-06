using System;
using System.Collections.Generic;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Aetheria-inspired visual ANSI-104 keyboard + 5-button mouse input configurator.
/// Supports live key-press highlighting, rainbow HSV action color-coding, collision-free
/// floating callouts with angled leader lines, category filtering, search, dual click-to-capture
/// and drag-and-drop rebinding, conflict displacement feedback, and reset-to-defaults.
/// </summary>
public sealed partial class ControlsInputPane : VBoxContainer
{
    private readonly InputBindings _bindings;
    private readonly bool _persistChanges;

    private readonly Button[] _catButtons = new Button[5];
    private LineEdit _searchEdit = null!;
    private Label _statusBanner = null!;
    private Button _cancelCaptureBtn = null!;
    private Button _unbindCaptureBtn = null!;
    private HBoxContainer _unassignedRow = null!;
    private Label _unassignedTitle = null!;
    private Control _diagramControl = null!;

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
    private Vector2 _dragStartPos;
    private Vector2 _pointerPos;
    private KeyCapDef? _hoveredKey;
    private PlacedActionLabel? _hoveredLabel;

    // Live hardware press highlight state
    private readonly HashSet<InputBindingCode> _livePressedCodes = new();
    private float _wheelUpFlash;
    private float _wheelDownFlash;

    // Cached layout metrics for mapping between unit coords and local _diagramControl pixels
    private float _unitScale = 24f;
    private Vector2 _originPx = Vector2.Zero;

    public ControlsInputPane(InputBindings bindings, bool persistChanges = true)
    {
        _bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistChanges = persistChanges;
        Name = "ControlsInputPane";
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 8);

        BuildUi();
        _bindings.Changed += OnBindingsChanged;
        RecomputeLayout();
    }

    public bool IsListeningForCapture => _listeningAction.HasValue;
    public bool IsSearchFocused => _searchEdit is not null && _searchEdit.HasFocus();
    public void ReleaseSearchFocus() => _searchEdit?.ReleaseFocus();
    public int ActivePlacedLabelCount => _layout?.PlacedLabels.Count ?? 0;
    public int UnassignedActionCount => _layout?.UnassignedActions.Count ?? 0;
    public Vector2 DiagramSize => _diagramControl?.Size ?? Vector2.Zero;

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

    public override void _ExitTree()
    {
        _bindings.Changed -= OnBindingsChanged;
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree())
        {
            return;
        }

        bool needsRedraw = false;
        float dt = (float)delta;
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
            _diagramControl.QueueRedraw();
        }
    }

    /// <summary>
    /// Called from <see cref="SettingsOverlay"/> / <see cref="Main._Input"/> while Settings is open.
    /// Tracks live pressed keys/buttons for diagram highlight, and consumes input when Listening.
    /// </summary>
    public bool HandleOverlayInput(InputEvent @event)
    {
        if (!IsVisibleInTree())
        {
            return false;
        }

        // Update live highlight state regardless of capture mode
        UpdateLivePressHighlight(@event);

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
                var action = _listeningAction.Value;
                int slot = _listeningSlot;
                _listeningAction = null;
                bool unbound = _bindings.Unbind(action, slot, persist: _persistChanges);
                var desc = InputActionCatalog.Get(action);
                SetStatus(
                    unbound
                        ? $"Unbound {desc.DisplayName} ({SlotLabel(slot)})."
                        : $"{desc.DisplayName} ({SlotLabel(slot)}) is already unbound.",
                    ImperialChrome.GoldCol);
                UpdateCaptureStrip();
                RecomputeLayout();
                return true;
            }

            var code = GodotInputMapper.ToBindingCode(key);
            if (!code.IsEmpty)
            {
                CompleteCapture(code);
            }
            return true;
        }

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            // Allow clicking Cancel / Unbind buttons cleanly during capture
            if (mb.ButtonIndex == MouseButton.Left &&
                (_cancelCaptureBtn.GetGlobalRect().HasPoint(mb.GlobalPosition) ||
                 _unbindCaptureBtn.GetGlobalRect().HasPoint(mb.GlobalPosition)))
            {
                return false;
            }

            var code = GodotInputMapper.ToBindingCode(mb);
            if (!code.IsEmpty)
            {
                CompleteCapture(code);
            }
            return true;
        }

        return false;
    }

    public void ResetDefaultsWithStatus()
    {
        CancelDrag();
        _listeningAction = null;
        _bindings.ResetAllToDefaults(persist: _persistChanges);
        SetStatus("All controls reset to Option A defaults.", ImperialChrome.CyanCol);
        UpdateCaptureStrip();
        RecomputeLayout();
    }

    public void SelectCategoryFilter(int categoryIndex)
    {
        _activeCategoryFilter = categoryIndex;
        RefreshCategoryButtons();
        RecomputeLayout();
    }

    public void SetSearchText(string text)
    {
        _searchQuery = (text ?? string.Empty).Trim();
        if (_searchEdit is not null && _searchEdit.Text != text)
        {
            _searchEdit.Text = text ?? string.Empty;
        }
        RecomputeLayout();
    }

    private void BuildUi()
    {
        // Header + Filter Row
        var topRow = new HBoxContainer();
        topRow.AddThemeConstantOverride("separation", 6);
        AddChild(topRow);

        (string Label, int Filter)[] cats =
        {
            ("ALL", -1),
            ("MOVE", (int)InputActionCategory.Movement),
            ("WEAPONS", (int)InputActionCategory.Weapons),
            ("TARGET", (int)InputActionCategory.Targeting),
            ("SYSTEM", (int)InputActionCategory.System)
        };

        for (int i = 0; i < cats.Length; i++)
        {
            int filterVal = cats[i].Filter;
            var btn = ImperialChrome.CreateButton(cats[i].Label, ImperialChrome.CyanCol, 11, 28f);
            btn.CustomMinimumSize = new Vector2(74f, 28f);
            btn.Pressed += () => SelectCategoryFilter(filterVal);
            topRow.AddChild(btn);
            _catButtons[i] = btn;
        }

        topRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        _searchEdit = new LineEdit
        {
            PlaceholderText = "Search action or key...",
            CustomMinimumSize = new Vector2(210f, 28f),
            ClearButtonEnabled = true
        };
        ImperialChrome.StyleLineEdit(_searchEdit, ImperialChrome.CyanCol, 12);
        _searchEdit.TextChanged += txt =>
        {
            _searchQuery = (txt ?? string.Empty).Trim();
            RecomputeLayout();
        };
        topRow.AddChild(_searchEdit);

        // Status / Capture strip
        var statusBar = new HBoxContainer();
        statusBar.AddThemeConstantOverride("separation", 8);
        AddChild(statusBar);

        _statusBanner = ImperialChrome.CreateLabel(
            "Click any key or callout badge to rebind (Right-click for Secondary)  •  Drag badge or key to assign",
            11,
            ImperialChrome.TextMuted);
        _statusBanner.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _statusBanner.ClipText = true;
        statusBar.AddChild(_statusBanner);

        _unbindCaptureBtn = ImperialChrome.CreateButton("UNBIND", ImperialChrome.RedCol, 11, 24f);
        _unbindCaptureBtn.CustomMinimumSize = new Vector2(74f, 24f);
        _unbindCaptureBtn.Visible = false;
        _unbindCaptureBtn.Pressed += () =>
        {
            if (_listeningAction is { } act)
            {
                int slot = _listeningSlot;
                _listeningAction = null;
                _bindings.Unbind(act, slot, persist: _persistChanges);
                SetStatus($"Unbound {InputActionCatalog.Get(act).DisplayName} ({SlotLabel(slot)}).", ImperialChrome.GoldCol);
                UpdateCaptureStrip();
                RecomputeLayout();
            }
        };
        statusBar.AddChild(_unbindCaptureBtn);

        _cancelCaptureBtn = ImperialChrome.CreateButton("CANCEL [ESC]", ImperialChrome.OrangeCol, 11, 24f);
        _cancelCaptureBtn.CustomMinimumSize = new Vector2(106f, 24f);
        _cancelCaptureBtn.Visible = false;
        _cancelCaptureBtn.Pressed += () => CancelCapture("Rebind cancelled.");
        statusBar.AddChild(_cancelCaptureBtn);

        // Interactive ANSI-104 Keyboard + Mouse Diagram Canvas
        var frame = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(740f, 285f)
        };
        var frameStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.065f, 0.055f, 0.96f),
            BorderColor = ImperialChrome.BorderCol,
            ContentMarginLeft = 6,
            ContentMarginRight = 6,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        frameStyle.SetBorderWidthAll(1);
        frame.AddThemeStyleboxOverride("panel", frameStyle);
        AddChild(frame);

        _diagramControl = new DiagramCanvas(this)
        {
            Name = "KeyboardDiagramCanvas",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop
        };
        frame.AddChild(_diagramControl);

        // Unassigned / tray strip
        _unassignedRow = new HBoxContainer();
        _unassignedRow.AddThemeConstantOverride("separation", 6);
        AddChild(_unassignedRow);

        _unassignedTitle = ImperialChrome.CreateLabel("UNASSIGNED:", 11, ImperialChrome.GoldCol);
        _unassignedRow.AddChild(_unassignedTitle);

        RefreshCategoryButtons();
    }

    private void OnBindingsChanged(InputBindings _)
    {
        RecomputeLayout();
    }

    private void RecomputeLayout()
    {
        _layout = InputLabelPlacer.ComputeLayout(_bindings, MatchesFilter);
        RebuildUnassignedTray();
        _diagramControl?.QueueRedraw();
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

    private void RebuildUnassignedTray()
    {
        if (_unassignedRow is null)
        {
            return;
        }

        for (int i = _unassignedRow.GetChildCount() - 1; i >= 1; i--)
        {
            var child = _unassignedRow.GetChild(i);
            _unassignedRow.RemoveChild(child);
            child.QueueFree();
        }

        var unassigned = _layout.UnassignedActions;
        if (unassigned.Count == 0)
        {
            _unassignedTitle.Text = "STATUS:";
            _unassignedTitle.AddThemeColorOverride("font_color", ImperialChrome.OliveCol);
            string summary = _activeCategoryFilter < 0 && string.IsNullOrEmpty(_searchQuery)
                ? $"All {InputActionCatalog.All.Count} actions bound  •  Click key/badge or drag-and-drop to rebind"
                : $"Showing {_layout.PlacedLabels.Count} filtered bound actions";
            _unassignedRow.AddChild(ImperialChrome.CreateLabel(summary, 11, ImperialChrome.TextMuted));
            return;
        }

        _unassignedTitle.Text = $"UNASSIGNED ({unassigned.Count}):";
        _unassignedTitle.AddThemeColorOverride("font_color", ImperialChrome.GoldCol);

        int shown = Math.Min(unassigned.Count, 7);
        for (int i = 0; i < shown; i++)
        {
            var item = unassigned[i];
            var accent = new Color(item.AccentColor.R, item.AccentColor.G, item.AccentColor.B, 1f);
            var chip = ImperialChrome.CreateButton(item.DisplayText, accent, 11, 24f);
            chip.CustomMinimumSize = new Vector2(0f, 24f);
            var capturedId = item.ActionId;
            chip.GuiInput += ev => OnUnassignedChipGuiInput(capturedId, ev);
            _unassignedRow.AddChild(chip);
        }
        if (unassigned.Count > shown)
        {
            _unassignedRow.AddChild(ImperialChrome.CreateLabel($"+{unassigned.Count - shown} more", 11, ImperialChrome.TextMuted));
        }
    }

    private void OnUnassignedChipGuiInput(InputActionId actionId, InputEvent ev)
    {
        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed)
        {
            _dragAction = actionId;
            _dragSlot = InputBindings.SlotPrimary;
            _dragActive = false;
            _dragStartPos = _diagramControl.GetLocalMousePosition();
            _pointerPos = _dragStartPos;
        }
        else if (ev is InputEventMouseButton mbUp && mbUp.ButtonIndex == MouseButton.Left && !mbUp.Pressed)
        {
            if (_dragAction == actionId && !_dragActive)
            {
                _dragAction = null;
                BeginCapture(actionId, InputBindings.SlotPrimary);
            }
            else if (_dragActive)
            {
                FinishDragAt(_diagramControl.GetLocalMousePosition());
            }
        }
        else if (ev is InputEventMouseMotion && _dragAction == actionId)
        {
            _pointerPos = _diagramControl.GetLocalMousePosition();
            if (!_dragActive && _pointerPos.DistanceTo(_dragStartPos) > 6f)
            {
                _dragActive = true;
            }
            UpdateHoverFromLocalPos(_pointerPos);
            _diagramControl.QueueRedraw();
        }
    }

    private void BeginCapture(InputActionId actionId, int slot)
    {
        var desc = InputActionCatalog.Get(actionId);
        if (!desc.IsRebindable)
        {
            SetStatus($"{desc.DisplayName} ({desc.DefaultPrimary.ToShortDisplayString()}) is system-reserved.", ImperialChrome.RedCol);
            return;
        }

        _listeningAction = actionId;
        _listeningSlot = slot;
        UpdateCaptureStrip();
        _diagramControl.QueueRedraw();
    }

    private void CancelCapture(string message)
    {
        _listeningAction = null;
        SetStatus(message, ImperialChrome.TextMuted);
        UpdateCaptureStrip();
        _diagramControl.QueueRedraw();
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
        Color bannerCol = res.RejectedReserved
            ? ImperialChrome.RedCol
            : (res.Displaced.HasValue ? ImperialChrome.GoldCol : ImperialChrome.CyanCol);
        SetStatus(res.StatusMessage, applied ? bannerCol : ImperialChrome.RedCol);
        UpdateCaptureStrip();
        RecomputeLayout();
    }

    private void UpdateCaptureStrip()
    {
        if (_listeningAction is { } action)
        {
            var desc = InputActionCatalog.Get(action);
            _statusBanner.Text = $"LISTENING FOR {desc.DisplayName.ToUpperInvariant()} ({SlotLabel(_listeningSlot)})  •  PRESS ANY KEY / MOUSE BUTTON  •  DEL UNBIND  •  ESC CANCEL";
            _statusBanner.AddThemeColorOverride("font_color", ImperialChrome.GoldCol);
            _cancelCaptureBtn.Visible = true;
            _unbindCaptureBtn.Visible = true;
        }
        else
        {
            _cancelCaptureBtn.Visible = false;
            _unbindCaptureBtn.Visible = false;
        }
    }

    private void SetStatus(string text, Color color)
    {
        _statusBanner.Text = text;
        _statusBanner.AddThemeColorOverride("font_color", color);
    }

    private void RefreshCategoryButtons()
    {
        int[] filters = { -1, 0, 1, 2, 3 };
        for (int i = 0; i < _catButtons.Length; i++)
        {
            bool selected = _activeCategoryFilter == filters[i];
            var btn = _catButtons[i];
            btn.AddThemeColorOverride("font_color", selected ? Colors.White : ImperialChrome.TextMuted);
            var box = new StyleBoxFlat
            {
                BgColor = selected ? new Color(0.14f, 0.25f, 0.27f, 1f) : ImperialChrome.BgInner,
                BorderColor = selected ? ImperialChrome.CyanCol : ImperialChrome.BorderCol,
                ContentMarginLeft = 6,
                ContentMarginRight = 6,
                ContentMarginTop = 3,
                ContentMarginBottom = 3
            };
            box.SetBorderWidthAll(selected ? 2 : 1);
            btn.AddThemeStyleboxOverride("normal", box);
            btn.AddThemeStyleboxOverride("hover", box);
            btn.AddThemeStyleboxOverride("focus", box);
        }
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
                    _diagramControl.QueueRedraw();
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
                        _diagramControl.QueueRedraw();
                    }
                }
                else
                {
                    bool changed = mb.Pressed ? _livePressedCodes.Add(code) : _livePressedCodes.Remove(code);
                    if (changed)
                    {
                        _diagramControl.QueueRedraw();
                    }
                }
            }
        }
    }

    private void OnDiagramGuiInput(InputEvent @event)
    {
        if (_listeningAction.HasValue)
        {
            return;
        }

        if (@event is InputEventMouseMotion mm)
        {
            _pointerPos = mm.Position;
            if (_dragAction.HasValue && !_dragActive && _pointerPos.DistanceTo(_dragStartPos) > 6f)
            {
                _dragActive = true;
            }
            UpdateHoverFromLocalPos(_pointerPos);
            _diagramControl.QueueRedraw();
        }
        else if (@event is InputEventMouseButton mb)
        {
            _pointerPos = mb.Position;
            UpdateHoverFromLocalPos(_pointerPos);

            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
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
                    if (_dragActive && _dragAction.HasValue)
                    {
                        FinishDragAt(mb.Position);
                    }
                    else
                    {
                        _dragAction = null;
                        HandleDiagramClick(mb.Position, InputBindings.SlotPrimary);
                    }
                }
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                CancelDrag();
                HandleDiagramClick(mb.Position, InputBindings.SlotSecondary);
            }
        }
    }

    private void FinishDragAt(Vector2 localPos)
    {
        var draggedAction = _dragAction;
        int draggedSlot = _dragSlot;
        CancelDrag();

        if (!draggedAction.HasValue)
        {
            return;
        }

        var targetKey = FindKeyAtPixel(localPos);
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

        Color bannerCol = res.RejectedReserved
            ? ImperialChrome.RedCol
            : (res.Displaced.HasValue ? ImperialChrome.GoldCol : ImperialChrome.CyanCol);
        SetStatus(res.StatusMessage, applied ? bannerCol : ImperialChrome.RedCol);
        RecomputeLayout();
    }

    private void CancelDrag()
    {
        _dragAction = null;
        _dragActive = false;
        _diagramControl?.QueueRedraw();
    }

    private void HandleDiagramClick(Vector2 localPos, int slot)
    {
        if (FindLabelAtPixel(localPos) is { } lbl)
        {
            BeginCapture(lbl.ActionId, slot);
            return;
        }

        if (FindKeyAtPixel(localPos) is { IsBindable: true } cap)
        {
            if (_layout.PrimaryKeyActions.TryGetValue(cap.KeyId, out var boundAction))
            {
                BeginCapture(boundAction, slot);
            }
            else
            {
                SetStatus(
                    $"{cap.BindingCode.ToShortDisplayString()} is unbound — click an action badge or drag one onto {cap.BindingCode.ToShortDisplayString()}.",
                    ImperialChrome.TextMuted);
            }
        }
    }

    private void UpdateHoverFromLocalPos(Vector2 localPos)
    {
        _hoveredLabel = _dragActive ? null : FindLabelAtPixel(localPos);
        _hoveredKey = _hoveredLabel is null ? FindKeyAtPixel(localPos) : null;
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

    private void ComputeUnitTransform()
    {
        Vector2 size = _diagramControl.Size;
        if (size.X < 40f || size.Y < 40f)
        {
            return;
        }

        float spanW = InputLabelPlacer.CanvasMaxX - InputLabelPlacer.CanvasMinX;
        float spanH = InputLabelPlacer.CanvasMaxY - InputLabelPlacer.CanvasMinY;
        _unitScale = MathF.Min((size.X - 12f) / spanW, (size.Y - 8f) / spanH);

        float usedW = spanW * _unitScale;
        float usedH = spanH * _unitScale;
        float leftPx = (size.X - usedW) * 0.5f;
        float topPx = (size.Y - usedH) * 0.5f;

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

    private void DrawDiagram()
    {
        if (_layout is null)
        {
            return;
        }

        ComputeUnitTransform();
        var font = ThemeDB.FallbackFont;
        float u = _unitScale;

        // 1. Mouse chassis silhouette behind mouse buttons
        var mouseBodyRect = UnitRectToPx(
            Ansi104KeyboardLayout.MouseBodyX - 0.12f,
            Ansi104KeyboardLayout.MouseBodyY - 0.12f,
            Ansi104KeyboardLayout.MouseBodyWidth + 0.24f,
            Ansi104KeyboardLayout.MouseBodyHeight + 0.24f,
            insetPx: 0f);
        _diagramControl.DrawRect(mouseBodyRect, new Color(0.09f, 0.11f, 0.09f, 0.90f), filled: true);
        _diagramControl.DrawRect(mouseBodyRect, ImperialChrome.BorderCol, filled: false, width: 1.5f);

        float palmLabelY = mouseBodyRect.End.Y - 12f;
        _diagramControl.DrawString(
            font,
            new Vector2(mouseBodyRect.Position.X + 4f, palmLabelY),
            "MOUSE",
            HorizontalAlignment.Center,
            mouseBodyRect.Size.X - 8f,
            Math.Clamp((int)(u * 0.36f), 8, 12),
            ImperialChrome.TextMuted);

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

            Color accent = isBound
                ? new Color(rgb.R, rgb.G, rgb.B, 1f)
                : ImperialChrome.BorderCol;

            Color fillCol;
            Color borderCol;
            Color textCol;
            float borderW = 1.2f;

            if (!cap.IsBindable)
            {
                fillCol = new Color(0.07f, 0.08f, 0.07f, 0.70f);
                borderCol = new Color(ImperialChrome.BorderCol.R, ImperialChrome.BorderCol.G, ImperialChrome.BorderCol.B, 0.40f);
                textCol = new Color(ImperialChrome.TextMuted.R, ImperialChrome.TextMuted.G, ImperialChrome.TextMuted.B, 0.35f);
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
                fillCol = new Color(ImperialChrome.CyanCol.R, ImperialChrome.CyanCol.G, ImperialChrome.CyanCol.B, 0.32f);
                borderCol = ImperialChrome.CyanCol;
                textCol = Colors.White;
                borderW = 2.2f;
            }
            else if (isBound)
            {
                fillCol = new Color(
                    accent.R * 0.24f + ImperialChrome.BgInner.R * 0.76f,
                    accent.G * 0.24f + ImperialChrome.BgInner.G * 0.76f,
                    accent.B * 0.24f + ImperialChrome.BgInner.B * 0.76f,
                    0.96f);
                borderCol = isHovered ? Colors.White : accent;
                textCol = accent;
                borderW = isHovered ? 2.0f : 1.5f;
            }
            else
            {
                fillCol = isHovered ? ImperialChrome.BgHover : ImperialChrome.BgInner;
                borderCol = isHovered ? ImperialChrome.CyanCol : new Color(ImperialChrome.BorderCol.R, ImperialChrome.BorderCol.G, ImperialChrome.BorderCol.B, 0.75f);
                textCol = isHovered ? ImperialChrome.TextLight : ImperialChrome.TextMuted;
            }

            _diagramControl.DrawRect(rect, fillCol, filled: true);
            _diagramControl.DrawRect(rect, borderCol, filled: false, width: borderW);

            if (!string.IsNullOrEmpty(cap.AltLabel))
            {
                int altSize = Math.Clamp((int)(u * 0.28f), 7, 10);
                _diagramControl.DrawString(
                    font,
                    new Vector2(rect.Position.X + 3f, rect.Position.Y + altSize + 1f),
                    cap.AltLabel,
                    HorizontalAlignment.Left,
                    rect.Size.X - 4f,
                    altSize,
                    new Color(textCol.R, textCol.G, textCol.B, 0.75f));
            }

            if (!string.IsNullOrEmpty(cap.MainLabel))
            {
                float maxCapW = MathF.Max(4f, rect.Size.X - 3f);
                int mainSize = (cap.Width < 0.95f || cap.MainLabel.Length > 4)
                    ? Math.Clamp((int)(u * 0.30f), 7, 10)
                    : Math.Clamp((int)(u * 0.36f), 8, 12);
                while (mainSize > 6 && font.GetStringSize(cap.MainLabel, HorizontalAlignment.Left, -1f, mainSize).X > maxCapW)
                {
                    mainSize--;
                }

                float baselineY = string.IsNullOrEmpty(cap.AltLabel)
                    ? rect.Position.Y + rect.Size.Y * 0.5f + mainSize * 0.36f
                    : rect.End.Y - 3f;
                _diagramControl.DrawString(
                    font,
                    new Vector2(rect.Position.X + 1.5f, baselineY),
                    cap.MainLabel,
                    HorizontalAlignment.Center,
                    maxCapW,
                    mainSize,
                    textCol);
            }
        }

        // 3a. Draw ALL leader lines first so no line ever paints over a callout badge
        int labelFontSize = Math.Clamp((int)(u * 0.31f), 8, 11);
        var labels = _layout.PlacedLabels;
        for (int i = 0; i < labels.Count; i++)
        {
            var lbl = labels[i];
            var accent = new Color(lbl.AccentColor.R, lbl.AccentColor.G, lbl.AccentColor.B, 1f);
            bool hovered = _hoveredLabel is { } hl && hl.ActionId == lbl.ActionId;
            bool listening = _listeningAction == lbl.ActionId;

            Vector2 pStart = UnitPointToPx(lbl.LineStartX, lbl.LineStartY);
            Vector2 pEnd = UnitPointToPx(lbl.LineEndX, lbl.LineEndY);

            Color lineCol = listening ? ImperialChrome.GoldCol : new Color(accent.R, accent.G, accent.B, hovered ? 1f : 0.78f);
            _diagramControl.DrawLine(pStart, pEnd, lineCol, width: hovered || listening ? 2.0f : 1.3f, antialiased: true);
            _diagramControl.DrawCircle(pStart, 2.3f, lineCol);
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
            Color boxBorder = listening ? ImperialChrome.GoldCol : (hovered ? Colors.White : accent);

            _diagramControl.DrawRect(boxRect, boxBg, filled: true);
            _diagramControl.DrawRect(boxRect, boxBorder, filled: false, width: listening || hovered ? 1.8f : 1.2f);

            // Left accent pip
            _diagramControl.DrawRect(new Rect2(boxRect.Position.X, boxRect.Position.Y, 3f, boxRect.Size.Y), boxBorder, filled: true);

            _diagramControl.DrawString(
                font,
                new Vector2(boxRect.Position.X + 5f, boxRect.Position.Y + boxRect.Size.Y * 0.5f + labelFontSize * 0.34f),
                lbl.DisplayText,
                HorizontalAlignment.Left,
                boxRect.Size.X - 7f,
                labelFontSize,
                listening ? Colors.White : accent);
        }

        // 4. Drag ghost badge under pointer
        if (_dragActive && _dragAction is { } dragId)
        {
            var desc = InputActionCatalog.Get(dragId);
            Vector2 ghostPos = _pointerPos + new Vector2(12f, -14f);
            Rect2 ghostRect = new(ghostPos, new Vector2(118f, 24f));
            _diagramControl.DrawRect(ghostRect, new Color(0.08f, 0.14f, 0.16f, 0.95f), filled: true);
            _diagramControl.DrawRect(ghostRect, ImperialChrome.CyanCol, filled: false, width: 1.8f);
            _diagramControl.DrawString(
                font,
                new Vector2(ghostRect.Position.X + 6f, ghostRect.Position.Y + 16f),
                $"{desc.ShortName} -> KEY",
                HorizontalAlignment.Left,
                ghostRect.Size.X - 10f,
                11,
                Colors.White);
        }
    }

    private static string SlotLabel(int slot) => slot == InputBindings.SlotPrimary ? "PRIMARY" : "SECONDARY";

    private sealed partial class DiagramCanvas : Control
    {
        private readonly ControlsInputPane _owner;

        public DiagramCanvas(ControlsInputPane owner)
        {
            _owner = owner;
        }

        public override void _Draw() => _owner.DrawDiagram();

        public override void _GuiInput(InputEvent @event) => _owner.OnDiagramGuiInput(@event);
    }
}
