using System;
using System.Collections.Generic;
using Godot;

namespace RustToDust.Client;

public sealed partial class DebugConsoleOverlay : CanvasLayer
{
    private const float HeightFraction = 0.42f;
    private const float MinPanelHeight = 220f;
    private const float MaxPanelHeight = 520f;

    private static readonly Color BackdropColor = new(0.04f, 0.06f, 0.09f, 0.90f);
    private static readonly Color AccentCyan = new(0.28f, 0.80f, 0.94f, 0.88f);
    private static readonly Color HeaderBg = new(0.06f, 0.10f, 0.14f, 0.96f);
    private static readonly Color InputBg = new(0.02f, 0.04f, 0.07f, 0.96f);

    private readonly DebugConsoleEngine _engine;
    private PanelContainer? _panel;
    private RichTextLabel? _logView;
    private LineEdit? _input;
    private bool _isOpen;
    private bool _updatingInputFromHistory;

    public DebugConsoleOverlay()
        : this(new DebugConsoleEngine())
    {
    }

    public DebugConsoleOverlay(DebugConsoleEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        Name = "DebugConsoleOverlay";
        Layer = 95;
        Visible = false;
        ProcessMode = ProcessModeEnum.Always;
    }

    public event Action<bool>? OpenChanged;

    public DebugConsoleEngine Engine => _engine;
    public bool IsOpen => _isOpen;
    public bool IsTextInputFocused => _isOpen && _input is not null && _input.HasFocus();

    public override void _Ready()
    {
        BuildUi();
        _engine.LineAppended += OnEngineLineAppended;
        _engine.LogCleared += OnEngineLogCleared;
        GetViewport().SizeChanged += UpdatePanelSize;
        UpdatePanelSize();

        _engine.Info("RustToDust debug console ready. Press Tab to autocomplete, Up/Down for history, ~ or Esc to close.");
        _engine.Info("Type 'help' for available commands.");
        RebuildLogView();
    }

    public override void _ExitTree()
    {
        _engine.LineAppended -= OnEngineLineAppended;
        _engine.LogCleared -= OnEngineLogCleared;
        if (GetViewport() is { } vp)
        {
            vp.SizeChanged -= UpdatePanelSize;
        }
    }

    public void Open()
    {
        if (_isOpen)
        {
            FocusInput();
            return;
        }
        _isOpen = true;
        Visible = true;
        UpdatePanelSize();
        FocusInput();
        OpenChanged?.Invoke(true);
    }

    public void Close()
    {
        if (!_isOpen)
        {
            return;
        }
        _isOpen = false;
        Visible = false;
        _input?.ReleaseFocus();
        OpenChanged?.Invoke(false);
    }

    public void Toggle()
    {
        if (_isOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    public void PrintLine(DebugConsoleLineKind kind, string text) => _engine.PrintLine(kind, text);

    public bool TryHandleOverlayInput(InputEvent @event)
    {
        if (!_isOpen || @event is not InputEventKey key || !key.Pressed)
        {
            return false;
        }

        if (key.Keycode == Key.Quoteleft || key.PhysicalKeycode == Key.Quoteleft)
        {
            if (!key.Echo)
            {
                Close();
            }
            return true;
        }

        if (key.Keycode == Key.Escape)
        {
            if (!key.Echo)
            {
                Close();
            }
            return true;
        }

        if (key.Keycode == Key.Up)
        {
            if (_input is not null)
            {
                SetInputTextInternal(_engine.HistoryUp(_input.Text));
                _input.CaretColumn = _input.Text.Length;
            }
            return true;
        }

        if (key.Keycode == Key.Down)
        {
            if (_input is not null)
            {
                SetInputTextInternal(_engine.HistoryDown(_input.Text));
                _input.CaretColumn = _input.Text.Length;
            }
            return true;
        }

        if (key.Keycode == Key.Tab)
        {
            if (!key.Echo && _input is not null)
            {
                DebugConsoleCompletionResult result = _engine.Complete(_input.Text);
                if (result.Changed)
                {
                    SetInputTextInternal(result.Text);
                    _input.CaretColumn = _input.Text.Length;
                }
                if (result.Candidates.Count > 1)
                {
                    _engine.Info($"Matches: {string.Join("  ", result.Candidates)}");
                }
            }
            return true;
        }

        return false;
    }

    private void BuildUi()
    {
        var monoFont = new SystemFont
        {
            FontNames = ["Cascadia Mono", "Consolas", "Monaspace Neon", "DejaVu Sans Mono", "Liberation Mono", "monospace"],
            Antialiasing = TextServer.FontAntialiasing.Gray
        };

        var panelStyle = new StyleBoxFlat
        {
            BgColor = BackdropColor,
            BorderColor = AccentCyan,
            BorderWidthBottom = 2,
            BorderWidthLeft = 0,
            BorderWidthRight = 0,
            BorderWidthTop = 0,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0
        };

        _panel = new PanelContainer
        {
            Name = "ConsolePanel",
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            OffsetTop = 0f,
            OffsetBottom = 320f,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _panel.AddThemeStyleboxOverride("panel", panelStyle);
        AddChild(_panel);

        var rootVBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        rootVBox.AddThemeConstantOverride("separation", 0);
        _panel.AddChild(rootVBox);

        var headerBar = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0f, 26f)
        };
        headerBar.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = HeaderBg,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 3,
            ContentMarginBottom = 3
        });
        rootVBox.AddChild(headerBar);

        var headerLabel = new Label
        {
            Text = "RUST TO DUST // DEBUG CONSOLE  [~ / ESC close | TAB complete | UP/DOWN history]",
            Modulate = new Color(0.65f, 0.90f, 0.98f, 0.95f)
        };
        headerLabel.AddThemeFontOverride("font", monoFont);
        headerLabel.AddThemeFontSizeOverride("font_size", 12);
        headerBar.AddChild(headerLabel);

        var logMargin = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        logMargin.AddThemeConstantOverride("margin_left", 10);
        logMargin.AddThemeConstantOverride("margin_right", 10);
        logMargin.AddThemeConstantOverride("margin_top", 6);
        logMargin.AddThemeConstantOverride("margin_bottom", 4);
        rootVBox.AddChild(logMargin);

        _logView = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FitContent = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        _logView.AddThemeFontOverride("normal_font", monoFont);
        _logView.AddThemeFontSizeOverride("normal_font_size", 13);
        _logView.AddThemeColorOverride("default_color", new Color(0.86f, 0.91f, 0.96f, 1f));
        logMargin.AddChild(_logView);

        var inputBar = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0f, 34f)
        };
        inputBar.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = InputBg,
            BorderColor = new Color(0.28f, 0.80f, 0.94f, 0.35f),
            BorderWidthTop = 1,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        });
        rootVBox.AddChild(inputBar);

        var inputRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        inputRow.AddThemeConstantOverride("separation", 6);
        inputBar.AddChild(inputRow);

        var prompt = new Label
        {
            Text = ">",
            Modulate = AccentCyan
        };
        prompt.AddThemeFontOverride("font", monoFont);
        prompt.AddThemeFontSizeOverride("font_size", 14);
        inputRow.AddChild(prompt);

        _input = new LineEdit
        {
            PlaceholderText = "help | time night | weather snow | hud off | freecam on | cam valere | fireworks status",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.All,
            ClearButtonEnabled = false,
            CaretBlink = true
        };
        _input.AddThemeFontOverride("font", monoFont);
        _input.AddThemeFontSizeOverride("font_size", 14);
        _input.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        _input.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        _input.TextSubmitted += OnTextSubmitted;
        _input.TextChanged += OnTextChanged;
        inputRow.AddChild(_input);
    }

    private void UpdatePanelSize()
    {
        if (_panel is null || !IsInsideTree())
        {
            return;
        }
        float vpHeight = GetViewport().GetVisibleRect().Size.Y;
        float height = Mathf.Clamp(vpHeight * HeightFraction, MinPanelHeight, MaxPanelHeight);
        _panel.OffsetBottom = height;
    }

    private void FocusInput()
    {
        if (_input is null || !IsInsideTree())
        {
            return;
        }
        _input.CallDeferred(Control.MethodName.GrabFocus);
        _input.CallDeferred(LineEdit.MethodName.SetCaretColumn, _input.Text.Length);
    }

    private void SetInputTextInternal(string value)
    {
        if (_input is null)
        {
            return;
        }
        _updatingInputFromHistory = true;
        _input.Text = value;
        _updatingInputFromHistory = false;
    }

    private void OnTextChanged(string _)
    {
        if (!_updatingInputFromHistory)
        {
            _engine.ResetHistoryCursor();
        }
    }

    private void OnTextSubmitted(string submittedText)
    {
        string command = submittedText ?? string.Empty;
        SetInputTextInternal(string.Empty);
        _engine.ExecuteLine(command);
        FocusInput();
    }

    private void OnEngineLineAppended(DebugConsoleLogLine line)
    {
        AppendLogLine(line);
    }

    private void OnEngineLogCleared()
    {
        _logView?.Clear();
    }

    private void RebuildLogView()
    {
        if (_logView is null)
        {
            return;
        }
        _logView.Clear();
        IReadOnlyList<DebugConsoleLogLine> lines = _engine.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            AppendLogLine(lines[i]);
        }
    }

    private void AppendLogLine(DebugConsoleLogLine line)
    {
        if (_logView is null)
        {
            return;
        }
        string colorHex = line.Kind switch
        {
            DebugConsoleLineKind.Echo => "#7dd3fc",
            DebugConsoleLineKind.Warn => "#fcd34d",
            DebugConsoleLineKind.Error => "#f87171",
            _ => "#dce8f5"
        };
        string escaped = EscapeBbCode(line.Text);
        _logView.AppendText($"[color={colorHex}]{escaped}[/color]\n");
    }

    private static string EscapeBbCode(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        return text.Replace("[", "[lb]", StringComparison.Ordinal);
    }
}
