using System;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Industrial Imperial main menu overlay over the live Sion 3D orbit backdrop,
/// plus the in-match <c>[ESC]</c> pause overlay — rendered via Thing 2 (<c>thing-ffi</c>)
/// on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class MainMenu : Godot.Node, IMainMenuUi
{
    public enum OverlayKind
    {
        Hidden,
        MainMenu,
        PauseOverlay
    }

    public static readonly string MainMenuSurfaceKey = MainMenuSurfaceBuilder.MainMenuSurfaceKey;
    public static readonly string PauseOverlaySurfaceKey = MainMenuSurfaceBuilder.PauseOverlaySurfaceKey;

    private readonly MainMenuController _controller = new();
    private ThingUiLayer? _thingUi;
    private InputBindings _inputBindings = new();
    private bool _persistInputBindings = true;
    private ControlsInputPane? _pauseControlsPane;
    private Rect2 _lastPauseEmbedRect;

    public MainMenu()
    {
        _controller.SoloMenuRequested += cs => SoloMenuRequested?.Invoke(cs);
        _controller.ServerBrowserRequested += cs => ServerBrowserRequested?.Invoke(cs);
        _controller.HostLobbyRequested += (p, n, m, pub, cs, sq) => HostLobbyRequested?.Invoke(p, n, m, pub, cs, sq);
        _controller.CallsignChanged += cs => CallsignChanged?.Invoke(cs);
        _controller.CosmeticsChanged += c => CosmeticsChanged?.Invoke(c);
        _controller.PreviewChassisChanged += ch => PreviewChassisChanged?.Invoke(ch);
        _controller.QuitRequested += () => QuitRequested?.Invoke();
        _controller.ResumeRequested += () => ResumeRequested?.Invoke();
        _controller.ReturnToMainMenuRequested += () => ReturnToMainMenuRequested?.Invoke();
        _controller.SettingsRequested += () => SettingsRequested?.Invoke();
        _controller.CustomizePanelOpened += () => CustomizePanelOpened?.Invoke();
        _controller.LinkBifrostRequested += () => LinkBifrostRequested?.Invoke();
        _controller.CancelBifrostLinkRequested += () => CancelBifrostLinkRequested?.Invoke();
        _controller.RefreshBifrostRequested += () => RefreshBifrostRequested?.Invoke();
        _controller.UnlinkBifrostRequested += () => UnlinkBifrostRequested?.Invoke();
        _controller.OpenClaimVerificationUrlRequested += () => OpenClaimVerificationUrlRequested?.Invoke();
        _controller.CopyClaimCodeRequested += () => CopyClaimCodeRequested?.Invoke();
        _controller.PauseControlsModeRequested += mode => _pauseControlsPane?.SetInputMode((ControlsInputMode)mode);
        _controller.PauseControlsCategoryRequested += cat => _pauseControlsPane?.SelectCategoryFilter(cat);
        _controller.PauseControlsUnbindRequested += () => _pauseControlsPane?.UnbindActiveCapture();
        _controller.PauseControlsCancelCaptureRequested += () => _pauseControlsPane?.CancelCapture("Rebind cancelled.");
        _controller.PauseControlsResetDefaultsRequested += () => _pauseControlsPane?.ResetDefaultsWithStatus();
    }

    public event Action<string>? SoloMenuRequested;
    public event Action<string>? ServerBrowserRequested;
    public event Action<int, string, ArenaMapKind, bool, string, byte>? HostLobbyRequested;
    public event Action<string>? CallsignChanged;
    public event Action<CosmeticLoadout>? CosmeticsChanged;
    public event Action<string>? PreviewChassisChanged;
    public event Action? QuitRequested;
    public event Action? ResumeRequested;
    public event Action? ReturnToMainMenuRequested;
    public event Action? SettingsRequested;
    public event Action? CustomizePanelOpened;
    public event Action? LinkBifrostRequested;
    public event Action? CancelBifrostLinkRequested;
    public event Action? RefreshBifrostRequested;
    public event Action? UnlinkBifrostRequested;
    public event Action? OpenClaimVerificationUrlRequested;
    public event Action? CopyClaimCodeRequested;

    public bool IsHostPanelOpen => _controller.IsHostPanelOpen;
    public bool IsCustomizePanelOpen => _controller.IsCustomizePanelOpen;
    public bool IsBriefingPanelOpen => _controller.IsBriefingPanelOpen;
    public bool IsPauseBriefingOpen => _controller.IsPauseBriefingOpen;
    public bool IsCapturingInput =>
        _controller.CurrentOverlayKind == MainMenuController.OverlayKind.PauseOverlay &&
        !_controller.IsPauseBriefingOpen &&
        _pauseControlsPane is { IsListeningForCapture: true };
    public ControlsInputPane? PauseControlsPane => _pauseControlsPane;
    public string PreviewChassisId => _controller.PreviewChassisId;
    public CosmeticLoadout CurrentCosmetics => _controller.CurrentCosmetics;
    public bool IsTextInputFocused => _controller.IsTextInputFocused;
    public string Callsign => _controller.Callsign;
    public byte SelectedHostSquadSize => _controller.SelectedHostSquadSize;

    public override void _Ready()
    {
        if (_pauseControlsPane is null)
        {
            MountPauseControlsPane();
        }
    }

    public override void _ExitTree()
    {
        if (_pauseControlsPane is not null)
        {
            _pauseControlsPane.StateChanged -= OnPauseControlsStateChanged;
            _pauseControlsPane.Dispose();
            _pauseControlsPane = null;
        }
    }

    public override void _Process(double delta)
    {
        if (_controller.CurrentOverlayKind == MainMenuController.OverlayKind.PauseOverlay &&
            !_controller.IsPauseBriefingOpen &&
            _pauseControlsPane is not null)
        {
            _pauseControlsPane.Tick((float)delta);
        }
    }

    public void BindInputBindings(InputBindings bindings, bool persistChanges)
    {
        _inputBindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
        _persistInputBindings = persistChanges;
        MountPauseControlsPane();
    }

    public void SyncPauseControlsMode(bool preferGamepad)
    {
        if (_pauseControlsPane is not null && !_pauseControlsPane.IsListeningForCapture)
        {
            _pauseControlsPane.SetInputMode(preferGamepad ? ControlsInputMode.Gamepad : ControlsInputMode.KeyboardMouse);
        }
    }

    public bool TryHandlePauseControlsInput(InputEvent @event)
    {
        if (_controller.CurrentOverlayKind != MainMenuController.OverlayKind.PauseOverlay ||
            _controller.IsPauseBriefingOpen ||
            _pauseControlsPane is null)
        {
            return false;
        }

        FindPauseCaptureActionButtonRects(out Rect2 cancelRect, out Rect2 unbindRect);
        return _pauseControlsPane.HandleOverlayInput(@event, cancelRect, unbindRect);
    }

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));
        if (_pauseControlsPane is null)
        {
            MountPauseControlsPane();
        }
        _thingUi.RegisterSchema(MainMenuSurfaceBuilder.MainMenuStateSchema, MainMenuSurfaceBuilder.BuildMainMenuSchemaMembers());
        _thingUi.RegisterSchema(MainMenuSurfaceBuilder.PauseStateSchema, MainMenuSurfaceBuilder.PauseStateMembers);
        _thingUi.RegisterSurface(MainMenuSurfaceBuilder.BuildMainMenuSurface(), _controller.HandleMainMenuCommand, _controller.OnMainMenuTextBlurred);
        _thingUi.RegisterSurface(
            MainMenuSurfaceBuilder.BuildPauseSurface(),
            _controller.HandlePauseCommand,
            null,
            OnPauseEmbed,
            OnPauseEmbedPointerInput);
        _controller.AttachUi(this);
        PushPauseControlsState();
        SetOverlayKind((OverlayKind)_controller.CurrentOverlayKind);
    }

    private void MountPauseControlsPane()
    {
        if (_pauseControlsPane is not null)
        {
            _pauseControlsPane.StateChanged -= OnPauseControlsStateChanged;
            _pauseControlsPane.Dispose();
        }
        _pauseControlsPane = new ControlsInputPane(_inputBindings, _persistInputBindings);
        _pauseControlsPane.StateChanged += OnPauseControlsStateChanged;
        PushPauseControlsState();
    }

    private void OnPauseControlsStateChanged()
    {
        PushPauseControlsState();
        _thingUi?.MarkDirty();
    }

    private void PushPauseControlsState()
    {
        if (_pauseControlsPane is null)
        {
            return;
        }
        _controller.SetPauseControlsState(
            (int)_pauseControlsPane.InputMode,
            _pauseControlsPane.ActiveCategoryFilter,
            _pauseControlsPane.StatusText,
            _pauseControlsPane.StatusColorKind,
            _pauseControlsPane.IsListeningForCapture,
            _pauseControlsPane.GetUnassignedSummaryText());
    }

    private void OnPauseEmbed(string slotKind, string slotId, Rect2 embedRect, HbGpuCanvas canvas, uint clipMin, uint clipMax)
    {
        if (string.Equals(slotKind, MainMenuSurfaceBuilder.PauseControlsSlotKind, StringComparison.Ordinal) &&
            string.Equals(slotId, MainMenuSurfaceBuilder.PauseControlsSlotId, StringComparison.Ordinal) &&
            !_controller.IsPauseBriefingOpen)
        {
            _lastPauseEmbedRect = embedRect;
            _pauseControlsPane?.RenderEmbed(embedRect, canvas, clipMin, clipMax);
        }
    }

    private bool OnPauseEmbedPointerInput(InputEvent @event)
    {
        if (_controller.CurrentOverlayKind != MainMenuController.OverlayKind.PauseOverlay ||
            _controller.IsPauseBriefingOpen ||
            _pauseControlsPane is null)
        {
            return false;
        }
        if (_thingUi is not null &&
            _thingUi.TryGetLastEmbedRect(MainMenuSurfaceBuilder.PauseControlsSlotKind, MainMenuSurfaceBuilder.PauseControlsSlotId, out Rect2 embedRect))
        {
            _lastPauseEmbedRect = embedRect;
        }
        return _pauseControlsPane.HandleDiagramPointerInput(@event, _lastPauseEmbedRect);
    }

    private void FindPauseCaptureActionButtonRects(out Rect2 cancelRect, out Rect2 unbindRect)
    {
        cancelRect = default;
        unbindRect = default;
        if (_thingUi is null)
        {
            return;
        }

        float cutoffY = _lastPauseEmbedRect.Size.Y > 1f ? _lastPauseEmbedRect.Position.Y : 400f;
        ThingRgba redBorder = ImperialThingPalette.ToThingRgba(ImperialThingPalette.WithAlpha(ImperialThingPalette.RedCol, 170));
        ThingRgba orangeBorder = ImperialThingPalette.ToThingRgba(ImperialThingPalette.WithAlpha(ImperialThingPalette.OrangeCol, 170));

        ThingCmd[] cmds = _thingUi.LastFrame.Commands;
        for (int i = 0; i < cmds.Length; i++)
        {
            ref readonly ThingCmd c = ref cmds[i];
            if (c.Kind != ThingNative.CmdStrokeRect || c.Y >= cutoffY || c.H > 32f)
            {
                continue;
            }
            if (c.Color.R == redBorder.R && c.Color.G == redBorder.G && c.Color.B == redBorder.B && c.Color.A == redBorder.A)
            {
                unbindRect = new Rect2(c.X, c.Y, c.W, c.H);
            }
            else if (c.Color.R == orangeBorder.R && c.Color.G == orangeBorder.G && c.Color.B == orangeBorder.B && c.Color.A == orangeBorder.A)
            {
                cancelRect = new Rect2(c.X, c.Y, c.W, c.H);
            }
        }
    }

    public void SetOverlayKind(OverlayKind kind)
    {
        if (kind != OverlayKind.PauseOverlay && _pauseControlsPane is { IsListeningForCapture: true })
        {
            _pauseControlsPane.CancelCapture("Rebind cancelled.");
        }
        _controller.SetOverlayKind((MainMenuController.OverlayKind)kind);
    }

    public void SetHostPanelOpen(bool open) => _controller.SetHostPanelOpen(open);
    public void SetCustomizePanelOpen(bool open) => _controller.SetCustomizePanelOpen(open);
    public void SetBriefingPanelOpen(bool open) => _controller.SetBriefingPanelOpen(open);
    public void SetPauseBriefingOpen(bool open)
    {
        if (_pauseControlsPane is { IsListeningForCapture: true })
        {
            _pauseControlsPane.CancelCapture("Rebind cancelled.");
        }
        _controller.SetPauseBriefingOpen(open);
    }
    public void SetEntitlementSnapshot(CosmeticEntitlementSnapshot? snapshot) => _controller.SetEntitlementSnapshot(snapshot);
    public void SetCosmetics(CosmeticLoadout? cosmetics) => _controller.SetCosmetics(cosmetics);
    public void SetPreviewChassis(string chassisId) => _controller.SetPreviewChassis(chassisId);
    public void SetCallsign(string callsign) => _controller.SetCallsign(callsign);

    public void SetDefaults(string callsign, string directoryUrl, ArenaMapKind defaultMap = ArenaMapKind.Sion, int defaultPort = 3076, byte defaultSquadSize = 1) =>
        _controller.SetDefaults(callsign, directoryUrl, defaultMap, defaultPort, defaultSquadSize);

    public void SetStatus(string? message, bool isError = false) => _controller.SetStatus(message, isError);
    public void SetHostError(string? message) => _controller.SetHostError(message);
    public void SetPauseContext(string contextLine) => _controller.SetPauseContext(contextLine);

    public void SetPauseOverlayData(
        string contextLine,
        string telemetryLine,
        string controlsSummary,
        string recentBroadcast,
        string attributionLine) =>
        _controller.SetPauseOverlayData(contextLine, telemetryLine, controlsSummary, recentBroadcast, attributionLine);

    public static SurfaceDocument BuildMainMenuSurface() => MainMenuSurfaceBuilder.BuildMainMenuSurface();
    public static SurfaceDocument BuildPauseSurface() => MainMenuSurfaceBuilder.BuildPauseSurface();

    void IMainMenuUi.AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray) =>
        _thingUi?.AdmitStateArray(providerId, schemaId, key, writeArray);

    void IMainMenuUi.ShowSurface(string providerId, string surfaceKey, bool isModal) =>
        _thingUi?.ShowSurface(providerId, surfaceKey, isModal);

    void IMainMenuUi.ClearSurface(string surfaceKey) =>
        _thingUi?.ClearSurface(surfaceKey);

    bool IMainMenuUi.IsNodeTextInputFocused(string surfaceKey, string nodeId) =>
        _thingUi is not null &&
        _thingUi.IsSurfaceTextInputFocused(surfaceKey) &&
        string.Equals(_thingUi.FocusedInputNodeId, nodeId, StringComparison.Ordinal);

    string? IMainMenuUi.LiveImeTextForFocusedNode(string surfaceKey, string nodeId) =>
        _thingUi is not null &&
        _thingUi.IsSurfaceTextInputFocused(surfaceKey) &&
        string.Equals(_thingUi.FocusedInputNodeId, nodeId, StringComparison.Ordinal)
            ? _thingUi.LiveImeText
            : null;

    void IMainMenuUi.ResetActiveSurfaceDrafts() =>
        _thingUi?.ResetActiveSurfaceDrafts();
}
