using System;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Industrial Imperial Settings overlay with left-rail submenu navigation
/// (<b>GRAPHICS</b> and <b>CONTROLS</b> active; Audio placeholder for a future pass).
/// Decoupled from <see cref="GraphicsSettings"/> persistence: receives values via
/// <see cref="SetGraphicsValues"/> and <see cref="BindInputBindings"/> and emits change/reset/back events.
/// </summary>
public sealed partial class SettingsOverlay : CanvasLayer
{
    public enum SettingsCategory
    {
        Graphics = 0,
        Controls = 1
    }

    private Control _root = null!;
    private ImperialChromePanel _panel = null!;
    private Button _graphicsTabBtn = null!;
    private Button _controlsTabBtn = null!;
    private Control _graphicsPane = null!;
    private ControlsInputPane _controlsPane = null!;
    private SettingsCategory _activeCategory = SettingsCategory.Graphics;
    private InputBindings _inputBindings = new();
    private bool _persistInputBindings = true;

    private readonly Button[] _vfxResButtons = new Button[3];
    private readonly Button[] _volSampleButtons = new Button[4];
    private readonly Button[] _sdfgiButtons = new Button[3];
    private readonly Button[] _displayModeButtons = new Button[2];
    private readonly Button[] _killCamButtons = new Button[2];

    private VfxResolutionScale _vfxRes = VfxResolutionScale.Half;
    private VolumetricSamples _volSamples = VolumetricSamples.Medium;
    private SdfgiQuality _sdfgi = SdfgiQuality.Balanced;
    private bool _borderlessFullscreen = true;
    private bool _killShotCamEnabled = true;
    private bool _built;

    public SettingsOverlay()
    {
        Layer = 22;
    }

    public event Action<VfxResolutionScale, VolumetricSamples, SdfgiQuality, bool, bool>? GraphicsChanged;
    public event Action? ResetDefaultsRequested;
    public event Action? BackRequested;

    public bool IsOpen => Visible;
    public SettingsCategory ActiveCategory => _activeCategory;
    public ControlsInputPane? ControlsPane => _controlsPane;
    public bool IsCapturingInput => Visible && _activeCategory == SettingsCategory.Controls && _controlsPane is { IsListeningForCapture: true };
    internal Rect2 PanelRect => _panel is not null ? _panel.GetRect() : default;

    public void BindInputBindings(InputBindings bindings, bool persistChanges)
    {
        _inputBindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistInputBindings = persistChanges;
        if (_built)
        {
            RebuildControlsPane();
        }
    }

    public bool TryHandleOverlayInput(InputEvent @event)
    {
        if (!Visible || !_built || _activeCategory != SettingsCategory.Controls)
        {
            return false;
        }
        return _controlsPane.HandleOverlayInput(@event);
    }

    public override void _Ready()
    {
        BuildUi();
        SetSettingsVisible(false);
    }

    public void SetSettingsVisible(bool visible)
    {
        Visible = visible;
        if (_root is not null)
        {
            _root.Visible = visible;
        }
    }

    public void SetGraphicsValues(
        VfxResolutionScale vfxRes,
        VolumetricSamples volSamples,
        SdfgiQuality sdfgi,
        bool borderlessFullscreen,
        bool killShotCamEnabled = true)
    {
        _vfxRes = vfxRes;
        _volSamples = volSamples;
        _sdfgi = sdfgi;
        _borderlessFullscreen = borderlessFullscreen;
        _killShotCamEnabled = killShotCamEnabled;
        if (_built)
        {
            RefreshSelectionVisuals();
        }
    }

    private void BuildUi()
    {
        _root = new Control
        {
            Name = "SettingsOverlayRoot",
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        var scrim = new ColorRect
        {
            Color = ImperialChrome.ScrimCol,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        scrim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(scrim);

        _panel = ImperialChrome.CreatePanel(
            ImperialChrome.OrangeCol,
            cornerLen: 18f,
            borderPx: 2f,
            bgAlpha: 0.94f,
            padH: 22,
            padV: 20);
        _panel.Name = "SettingsPanel";
        _panel.AnchorLeft = 0.5f;
        _panel.AnchorRight = 0.5f;
        _panel.AnchorTop = 0.5f;
        _panel.AnchorBottom = 0.5f;
        _panel.OffsetLeft = -440f;
        _panel.OffsetRight = 440f;
        _panel.OffsetTop = -280f;
        _panel.OffsetBottom = 280f;
        _root.AddChild(_panel);

        var outerVbox = new VBoxContainer();
        outerVbox.AddThemeConstantOverride("separation", 12);
        _panel.AddChild(outerVbox);

        // Header
        var headerRow = new HBoxContainer();
        headerRow.AddThemeConstantOverride("separation", 12);
        outerVbox.AddChild(headerRow);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 2);
        headerRow.AddChild(titleCol);
        titleCol.AddChild(ImperialChrome.CreateLabel("SYSTEM CONFIGURATION  •  SUBMENU", 11, ImperialChrome.GoldCol));
        titleCol.AddChild(ImperialChrome.CreateLabel("SETTINGS", 24, ImperialChrome.TextLight));

        var liveBadge = ImperialChrome.CreateLabel("LIVE APPLY  •  NO RESTART", 11, ImperialChrome.CyanCol, HorizontalAlignment.Right);
        liveBadge.VerticalAlignment = VerticalAlignment.Bottom;
        headerRow.AddChild(liveBadge);

        outerVbox.AddChild(ImperialChrome.MakeRule());

        // Main Split: Submenu Rail + Content Pane
        var split = new HBoxContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        split.AddThemeConstantOverride("separation", 18);
        outerVbox.AddChild(split);

        var navCol = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(168f, 0f)
        };
        navCol.AddThemeConstantOverride("separation", 8);
        split.AddChild(navCol);

        navCol.AddChild(ImperialChrome.CreateLabel("CATEGORIES", 10, ImperialChrome.TextMuted));

        _graphicsTabBtn = ImperialChrome.CreateButton("GRAPHICS", ImperialChrome.CyanCol, 13, 38f);
        StyleSegmentedButton(_graphicsTabBtn, selected: true, ImperialChrome.CyanCol);
        _graphicsTabBtn.Pressed += () => SelectCategory(SettingsCategory.Graphics);
        navCol.AddChild(_graphicsTabBtn);

        _controlsTabBtn = ImperialChrome.CreateButton("CONTROLS", ImperialChrome.CyanCol, 13, 38f);
        StyleSegmentedButton(_controlsTabBtn, selected: false, ImperialChrome.CyanCol);
        _controlsTabBtn.Pressed += () => SelectCategory(SettingsCategory.Controls);
        navCol.AddChild(_controlsTabBtn);

        var audioTabBtn = ImperialChrome.CreateButton("AUDIO  [SOON]", ImperialChrome.BorderCol, 12, 34f);
        audioTabBtn.Disabled = true;
        audioTabBtn.TooltipText = "Audio controls arrive in a future pass";
        navCol.AddChild(audioTabBtn);

        var vSep = new VSeparator();
        vSep.AddThemeStyleboxOverride("separator", new StyleBoxLine
        {
            Color = new Color(ImperialChrome.BorderCol.R, ImperialChrome.BorderCol.G, ImperialChrome.BorderCol.B, 0.75f),
            Thickness = 1,
            Vertical = true
        });
        split.AddChild(vSep);

        _graphicsPane = new VBoxContainer
        {
            Name = "GraphicsSettingsPane",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        ((VBoxContainer)_graphicsPane).AddThemeConstantOverride("separation", 12);
        split.AddChild(_graphicsPane);

        _graphicsPane.AddChild(ImperialChrome.CreateLabel("GRAPHICS  •  VOLUMETRICS, GI & DISPLAY", 14, ImperialChrome.CyanCol));

        // 1. VFX / Fog Resolution
        AddSettingRow(
            _graphicsPane,
            "VFX / FOG RESOLUTION",
            "Compute resolution for raymarched smoke, fireballs & plumes (Full = 1:1 native)",
            new[]
            {
                ("Half (0.5x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Half))),
                ("High (0.75x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.ThreeQuarter))),
                ("Full (1.0x)", (Action)(() => OnGraphicsOptionSelected(vfxRes: VfxResolutionScale.Full)))
            },
            _vfxResButtons);

        // 2. Volumetric Sample Count
        AddSettingRow(
            _graphicsPane,
            "VOLUMETRIC SAMPLE COUNT",
            "Raymarch step budget per pixel (higher = smoother volume density & gradients)",
            new[]
            {
                ("Low (8)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Low))),
                ("Medium (10)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Medium))),
                ("High (16)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.High))),
                ("Ultra (24)", (Action)(() => OnGraphicsOptionSelected(volSamples: VolumetricSamples.Ultra)))
            },
            _volSampleButtons);

        // 3. Global Illumination (SDFGI)
        AddSettingRow(
            _graphicsPane,
            "GLOBAL ILLUMINATION (SDFGI)",
            "Signed-distance multi-bounce sky & terrain indirect lighting",
            new[]
            {
                ("Off", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Off))),
                ("Balanced", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.Balanced))),
                ("High", (Action)(() => OnGraphicsOptionSelected(sdfgi: SdfgiQuality.High)))
            },
            _sdfgiButtons);

        // 4. Display Mode
        AddSettingRow(
            _graphicsPane,
            "DISPLAY MODE",
            "Window presentation mode (also toggleable anytime via Alt+Enter or F11)",
            new[]
            {
                ("Borderless Fullscreen", (Action)(() => OnGraphicsOptionSelected(borderlessFullscreen: true))),
                ("Windowed", (Action)(() => OnGraphicsOptionSelected(borderlessFullscreen: false)))
            },
            _displayModeButtons);

        // 5. Kill-Shot Cam
        AddSettingRow(
            _graphicsPane,
            "KILL-SHOT CAM",
            "Slow-motion cinematic orbit on safe kills (cancels instantly on input or danger)",
            new[]
            {
                ("ON", (Action)(() => OnGraphicsOptionSelected(killShotCamEnabled: true))),
                ("OFF", (Action)(() => OnGraphicsOptionSelected(killShotCamEnabled: false)))
            },
            _killCamButtons);

        _controlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings)
        {
            Visible = false
        };
        split.AddChild(_controlsPane);

        outerVbox.AddChild(ImperialChrome.MakeRule());

        // Footer
        var footerRow = new HBoxContainer();
        footerRow.AddThemeConstantOverride("separation", 10);
        outerVbox.AddChild(footerRow);

        var resetBtn = ImperialChrome.CreateButton("RESET DEFAULTS", ImperialChrome.GoldCol, 13, 36f);
        resetBtn.CustomMinimumSize = new Vector2(180f, 36f);
        resetBtn.Pressed += () =>
        {
            if (_activeCategory == SettingsCategory.Controls)
            {
                _controlsPane.ResetDefaultsWithStatus();
            }
            else
            {
                ResetDefaultsRequested?.Invoke();
            }
        };
        footerRow.AddChild(resetBtn);

        footerRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

        var backBtn = ImperialChrome.CreateButton("BACK  [ESC]", ImperialChrome.OrangeCol, 13, 36f);
        backBtn.CustomMinimumSize = new Vector2(160f, 36f);
        backBtn.Pressed += () => BackRequested?.Invoke();
        footerRow.AddChild(backBtn);

        _built = true;
        RefreshSelectionVisuals();
        SelectCategory(_activeCategory);
    }

    private void RebuildControlsPane()
    {
        if (_controlsPane is null) return;
        var parent = _controlsPane.GetParent();
        int idx = _controlsPane.GetIndex();
        parent.RemoveChild(_controlsPane);
        _controlsPane.QueueFree();

        _controlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings)
        {
            Visible = _activeCategory == SettingsCategory.Controls
        };
        parent.AddChild(_controlsPane);
        parent.MoveChild(_controlsPane, idx);
    }

    private static void AddSettingRow(
        Control parent,
        string labelText,
        string hintText,
        (string Text, Action OnSelect)[] options,
        Button[] targetButtons)
    {
        var block = new VBoxContainer();
        block.AddThemeConstantOverride("separation", 4);
        parent.AddChild(block);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        block.AddChild(row);

        var lbl = ImperialChrome.CreateLabel(labelText, 12, ImperialChrome.TextLight);
        lbl.CustomMinimumSize = new Vector2(228f, 0f);
        lbl.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(lbl);

        var btnGroup = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        btnGroup.AddThemeConstantOverride("separation", 6);
        row.AddChild(btnGroup);

        for (int i = 0; i < options.Length; i++)
        {
            var (text, onSelect) = options[i];
            var btn = ImperialChrome.CreateButton(text, ImperialChrome.CyanCol, 12, 32f);
            btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            btn.Pressed += onSelect;
            btnGroup.AddChild(btn);
            targetButtons[i] = btn;
        }

        var hint = ImperialChrome.CreateLabel(hintText, 10, ImperialChrome.TextMuted);
        block.AddChild(hint);
    }

    public void SelectCategory(SettingsCategory category)
    {
        _activeCategory = category;
        if (!_built)
        {
            return;
        }

        _graphicsPane.Visible = category == SettingsCategory.Graphics;
        _controlsPane.Visible = category == SettingsCategory.Controls;
        StyleSegmentedButton(_graphicsTabBtn, category == SettingsCategory.Graphics, ImperialChrome.CyanCol);
        StyleSegmentedButton(_controlsTabBtn, category == SettingsCategory.Controls, ImperialChrome.CyanCol);

        if (category == SettingsCategory.Controls)
        {
            _panel.OffsetLeft = -560f;
            _panel.OffsetRight = 560f;
            _panel.OffsetTop = -310f;
            _panel.OffsetBottom = 310f;
        }
        else
        {
            _panel.OffsetLeft = -440f;
            _panel.OffsetRight = 440f;
            _panel.OffsetTop = -280f;
            _panel.OffsetBottom = 280f;
        }
    }

    private void OnGraphicsOptionSelected(
        VfxResolutionScale? vfxRes = null,
        VolumetricSamples? volSamples = null,
        SdfgiQuality? sdfgi = null,
        bool? borderlessFullscreen = null,
        bool? killShotCamEnabled = null)
    {
        VfxResolutionScale nextRes = vfxRes ?? _vfxRes;
        VolumetricSamples nextSamples = volSamples ?? _volSamples;
        SdfgiQuality nextSdfgi = sdfgi ?? _sdfgi;
        bool nextFullscreen = borderlessFullscreen ?? _borderlessFullscreen;
        bool nextKillCam = killShotCamEnabled ?? _killShotCamEnabled;

        if (nextRes == _vfxRes
            && nextSamples == _volSamples
            && nextSdfgi == _sdfgi
            && nextFullscreen == _borderlessFullscreen
            && nextKillCam == _killShotCamEnabled)
        {
            return;
        }

        _vfxRes = nextRes;
        _volSamples = nextSamples;
        _sdfgi = nextSdfgi;
        _borderlessFullscreen = nextFullscreen;
        _killShotCamEnabled = nextKillCam;
        RefreshSelectionVisuals();
        GraphicsChanged?.Invoke(_vfxRes, _volSamples, _sdfgi, _borderlessFullscreen, _killShotCamEnabled);
    }

    private void RefreshSelectionVisuals()
    {
        for (int i = 0; i < _vfxResButtons.Length; i++)
        {
            StyleSegmentedButton(_vfxResButtons[i], i == (int)_vfxRes, ImperialChrome.CyanCol);
        }
        for (int i = 0; i < _volSampleButtons.Length; i++)
        {
            StyleSegmentedButton(_volSampleButtons[i], i == (int)_volSamples, ImperialChrome.CyanCol);
        }
        for (int i = 0; i < _sdfgiButtons.Length; i++)
        {
            StyleSegmentedButton(_sdfgiButtons[i], i == (int)_sdfgi, ImperialChrome.OliveCol);
        }
        StyleSegmentedButton(_displayModeButtons[0], _borderlessFullscreen, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_displayModeButtons[1], !_borderlessFullscreen, ImperialChrome.OrangeCol);
        StyleSegmentedButton(_killCamButtons[0], _killShotCamEnabled, ImperialChrome.CyanCol);
        StyleSegmentedButton(_killCamButtons[1], !_killShotCamEnabled, ImperialChrome.OrangeCol);
    }

    private static void StyleSegmentedButton(Button btn, bool selected, Color accentColor)
    {
        if (selected)
        {
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.AddThemeColorOverride("font_color", Colors.White);
            btn.AddThemeColorOverride("font_hover_color", Colors.White);
            btn.AddThemeColorOverride("font_pressed_color", accentColor);

            var activeBox = MakeSegmentBox(
                new Color(accentColor.R * 0.24f + ImperialChrome.BgPressed.R * 0.76f,
                          accentColor.G * 0.24f + ImperialChrome.BgPressed.G * 0.76f,
                          accentColor.B * 0.24f + ImperialChrome.BgPressed.B * 0.76f,
                          1f),
                accentColor,
                borderW: 2);
            btn.AddThemeStyleboxOverride("normal", activeBox);
            btn.AddThemeStyleboxOverride("hover", activeBox);
            btn.AddThemeStyleboxOverride("pressed", activeBox);
            btn.AddThemeStyleboxOverride("focus", activeBox);
        }
        else
        {
            btn.AddThemeFontSizeOverride("font_size", 12);
            btn.AddThemeColorOverride("font_color", ImperialChrome.TextMuted);
            btn.AddThemeColorOverride("font_hover_color", ImperialChrome.TextLight);
            btn.AddThemeColorOverride("font_pressed_color", accentColor);

            var normal = MakeSegmentBox(ImperialChrome.BgInner, ImperialChrome.BorderCol, borderW: 1);
            var hover = MakeSegmentBox(ImperialChrome.BgHover, new Color(accentColor.R, accentColor.G, accentColor.B, 0.75f), borderW: 1);
            var pressed = MakeSegmentBox(ImperialChrome.BgPressed, accentColor, borderW: 2);
            btn.AddThemeStyleboxOverride("normal", normal);
            btn.AddThemeStyleboxOverride("hover", hover);
            btn.AddThemeStyleboxOverride("pressed", pressed);
            btn.AddThemeStyleboxOverride("focus", hover);
        }
    }

    private static StyleBoxFlat MakeSegmentBox(Color bg, Color border, int borderW)
    {
        var box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 5,
            ContentMarginBottom = 5
        };
        box.SetBorderWidthAll(borderW);
        return box;
    }
}
