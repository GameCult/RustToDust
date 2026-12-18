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
    public string PreviewChassisId => _controller.PreviewChassisId;
    public CosmeticLoadout CurrentCosmetics => _controller.CurrentCosmetics;
    public bool IsTextInputFocused => _controller.IsTextInputFocused;
    public string Callsign => _controller.Callsign;
    public byte SelectedHostSquadSize => _controller.SelectedHostSquadSize;

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));
        _thingUi.RegisterSchema(MainMenuSurfaceBuilder.MainMenuStateSchema, MainMenuSurfaceBuilder.BuildMainMenuSchemaMembers());
        _thingUi.RegisterSchema(MainMenuSurfaceBuilder.PauseStateSchema, MainMenuSurfaceBuilder.PauseStateMembers);
        _thingUi.RegisterSurface(MainMenuSurfaceBuilder.BuildMainMenuSurface(), _controller.HandleMainMenuCommand, _controller.OnMainMenuTextBlurred);
        _thingUi.RegisterSurface(MainMenuSurfaceBuilder.BuildPauseSurface(), _controller.HandlePauseCommand);
        _controller.AttachUi(this);
        SetOverlayKind((OverlayKind)_controller.CurrentOverlayKind);
    }

    public void SetOverlayKind(OverlayKind kind) =>
        _controller.SetOverlayKind((MainMenuController.OverlayKind)kind);

    public void SetHostPanelOpen(bool open) => _controller.SetHostPanelOpen(open);
    public void SetCustomizePanelOpen(bool open) => _controller.SetCustomizePanelOpen(open);
    public void SetBriefingPanelOpen(bool open) => _controller.SetBriefingPanelOpen(open);
    public void SetPauseBriefingOpen(bool open) => _controller.SetPauseBriefingOpen(open);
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
