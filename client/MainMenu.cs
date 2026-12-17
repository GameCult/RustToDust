using System;
using System.Globalization;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

/// <summary>
/// Industrial Imperial main menu overlay over the live Sion 3D orbit backdrop,
/// plus the in-match <c>[ESC]</c> pause overlay — rendered via Thing 2 (<c>thing-ffi</c>)
/// on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class MainMenu : Godot.Node
{
    public enum OverlayKind
    {
        Hidden,
        MainMenu,
        PauseOverlay
    }

    public static readonly string MainMenuSurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "main_menu");
    public static readonly string PauseOverlaySurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "pause_overlay");

    private const string MainMenuStateSchema = "rtd.main_menu.state.v1";
    private const string MainMenuStateKey = "rtd:state:main_menu";
    private const string PauseStateSchema = "rtd.pause.state.v1";
    private const string PauseStateKey = "rtd:state:pause";
    private const string StockOptionValue = "stock";

    private static readonly SelectOption[] SquadOptions =
    {
        new("1", "FFA (1)"),
        new("2", "DUO (2)"),
        new("3", "TRIO (3)"),
        new("4", "QUAD (4)")
    };

    private static readonly SelectOption[] MapOptions =
    {
        new("sion", "SION (3KM ALPINE)"),
        new("desert", "DESERT RING")
    };

    private static readonly SelectOption[] ChassisPreviewOptions = BuildChassisPreviewOptions();
    private static readonly SelectOption[] LiveryOptions = BuildCosmeticOptions("Stock (Olive / Orange)", CosmeticCatalog.Liveries);
    private static readonly SelectOption[] DorsalBoltOnOptions = BuildCosmeticOptions("None", CosmeticCatalog.DorsalBoltOns);
    private static readonly SelectOption[] ShoulderBoltOnOptions = BuildCosmeticOptions("None", CosmeticCatalog.ShoulderBoltOns);
    private static readonly SelectOption[] PodAccentOptions = BuildCosmeticOptions("Stock Drop Pod", CosmeticCatalog.PodAccents);

    private static SelectOption[] BuildChassisPreviewOptions()
    {
        var all = Catalog.AllChassis;
        var opts = new SelectOption[all.Count];
        for (int i = 0; i < all.Count; i++)
        {
            opts[i] = new SelectOption(all[i].Id, all[i].Name.ToUpperInvariant());
        }
        return opts;
    }

    private static SelectOption[] BuildCosmeticOptions(string stockLabel, System.Collections.Generic.IReadOnlyList<CosmeticDef> defs)
    {
        var opts = new SelectOption[defs.Count + 1];
        opts[0] = new SelectOption(StockOptionValue, stockLabel);
        for (int i = 0; i < defs.Count; i++)
        {
            opts[i + 1] = new SelectOption(defs[i].Id, defs[i].DisplayName);
        }
        return opts;
    }

    private static string ToOptionValue(string? cosmeticId) =>
        string.IsNullOrEmpty(cosmeticId) ? StockOptionValue : cosmeticId;

    private static string FromOptionValue(string? optionValue) =>
        string.IsNullOrWhiteSpace(optionValue) || string.Equals(optionValue, StockOptionValue, StringComparison.Ordinal)
            ? string.Empty
            : optionValue.Trim();

    private ThingUiLayer? _thingUi;
    private OverlayKind _overlayKind = OverlayKind.Hidden;

    private string _callsign = GameSettings.DefaultCallsign;
    private byte _soloSquadSize = 3;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _hostPanelOpen;
    private bool _customizePanelOpen;
    private string _previewChassisId = Catalog.Paladin.Id;
    private CosmeticLoadout _cosmetics = CosmeticLoadout.Default;
    private CosmeticEntitlementSnapshot _entitlementSnapshot = CosmeticEntitlementSnapshot.Empty;
    private string _serverName = "Rust to Dust";
    private string _portText = "3076";
    private ArenaMapKind _hostMap = ArenaMapKind.Sion;
    private byte _hostSquadSize = 3;
    private bool _listPublic;
    private string _directoryUrl = string.Empty;
    private string _directoryHint = "Directory: https://eureka.gamecult.org/rtd-directory";
    private string _hostError = string.Empty;
    private string _pauseContext = "COMBAT ACTIVE";

    public event Action<ArenaMapKind, string, byte>? PlaySoloRequested;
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
    public event Action? OpenBifrostShopRequested;
    public event Action? OpenClaimVerificationUrlRequested;
    public event Action? CopyClaimCodeRequested;

    public bool IsHostPanelOpen => _hostPanelOpen;
    public bool IsCustomizePanelOpen => _customizePanelOpen;
    public string PreviewChassisId => _previewChassisId;
    public CosmeticLoadout CurrentCosmetics => _cosmetics;

    public bool IsTextInputFocused =>
        _overlayKind == OverlayKind.MainMenu &&
        (_thingUi?.IsSurfaceTextInputFocused(MainMenuSurfaceKey) ?? false);

    public string Callsign
    {
        get
        {
            if (_thingUi is not null &&
                _thingUi.IsSurfaceTextInputFocused(MainMenuSurfaceKey) &&
                string.Equals(_thingUi.FocusedInputNodeId, "mm_callsign", StringComparison.Ordinal))
            {
                return GameSettings.SanitizeCallsign(_thingUi.LiveImeText);
            }
            return GameSettings.SanitizeCallsign(_callsign);
        }
    }

    public byte SelectedSoloSquadSize => _soloSquadSize;
    public byte SelectedHostSquadSize => _hostSquadSize;

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));

        var schemaMembers = new string[20 + MainMenuCosmeticsState.SchemaMembers.Length];
        string[] baseMembers =
        {
            "callsign",
            "solo_squad",
            "status_text",
            "show_status_info",
            "show_status_error",
            "show_host_panel",
            "server_name",
            "port",
            "host_map",
            "host_squad",
            "list_public",
            "directory_hint",
            "host_error",
            "show_host_error",
            "show_customize_panel",
            "cos_chassis",
            "cos_livery",
            "cos_dorsal",
            "cos_shoulder",
            "cos_pod"
        };
        Array.Copy(baseMembers, schemaMembers, baseMembers.Length);
        Array.Copy(MainMenuCosmeticsState.SchemaMembers, 0, schemaMembers, baseMembers.Length, MainMenuCosmeticsState.SchemaMembers.Length);
        _thingUi.RegisterSchema(MainMenuStateSchema, schemaMembers);

        _thingUi.RegisterSchema(
            PauseStateSchema,
            "context");

        _thingUi.RegisterSurface(BuildMainMenuSurface(), HandleMainMenuCommand, OnMainMenuTextBlurred);
        _thingUi.RegisterSurface(BuildPauseSurface(), HandlePauseCommand);

        PushMainMenuState();
        PushPauseState();

        if (_overlayKind == OverlayKind.MainMenu)
        {
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, MainMenuSurfaceKey, isModal: true);
        }
        else if (_overlayKind == OverlayKind.PauseOverlay)
        {
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, PauseOverlaySurfaceKey, isModal: true);
        }
    }

    public void SetOverlayKind(OverlayKind kind)
    {
        _overlayKind = kind;
        if (_thingUi is null)
        {
            return;
        }

        switch (kind)
        {
            case OverlayKind.MainMenu:
                PushMainMenuState();
                _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, MainMenuSurfaceKey, isModal: true);
                break;

            case OverlayKind.PauseOverlay:
                PushPauseState();
                _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, PauseOverlaySurfaceKey, isModal: true);
                break;

            default:
                _thingUi.ClearSurface(MainMenuSurfaceKey);
                _thingUi.ClearSurface(PauseOverlaySurfaceKey);
                break;
        }
    }

    public void SetHostPanelOpen(bool open)
    {
        _hostPanelOpen = open;
        if (open)
        {
            _customizePanelOpen = false;
            _hostError = string.Empty;
        }
        PushMainMenuState();
    }

    public void SetCustomizePanelOpen(bool open)
    {
        _customizePanelOpen = open;
        if (open)
        {
            _hostPanelOpen = false;
        }
        PushMainMenuState();
        if (open)
        {
            CustomizePanelOpened?.Invoke();
        }
    }

    public void SetEntitlementSnapshot(CosmeticEntitlementSnapshot? snapshot)
    {
        CosmeticEntitlementSnapshot safe = snapshot ?? CosmeticEntitlementSnapshot.Empty;
        if (!Equals(_entitlementSnapshot, safe))
        {
            _entitlementSnapshot = safe;
            PushMainMenuState();
        }
    }

    public void SetCosmetics(CosmeticLoadout? cosmetics)
    {
        CosmeticLoadout safe = CosmeticCatalog.Sanitize(cosmetics);
        if (!Equals(_cosmetics, safe))
        {
            _cosmetics = safe;
            PushMainMenuState();
        }
    }

    public void SetPreviewChassis(string chassisId)
    {
        if (!string.IsNullOrWhiteSpace(chassisId) &&
            Catalog.ChassisById.TryGetValue(chassisId.Trim(), out ChassisSpec? spec) &&
            !string.Equals(_previewChassisId, spec.Id, StringComparison.Ordinal))
        {
            _previewChassisId = spec.Id;
            PushMainMenuState();
            PreviewChassisChanged?.Invoke(_previewChassisId);
        }
    }

    public void SetCallsign(string callsign)
    {
        string sanitized = GameSettings.SanitizeCallsign(callsign);
        bool editingCallsign = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(MainMenuSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "mm_callsign", StringComparison.Ordinal);
        if (!editingCallsign && !string.Equals(_callsign, sanitized, StringComparison.Ordinal))
        {
            _callsign = sanitized;
            PushMainMenuState();
        }
    }

    public void SetDefaults(string callsign, string directoryUrl, ArenaMapKind defaultMap = ArenaMapKind.Sion, int defaultPort = 3076, byte defaultSquadSize = 3)
    {
        _directoryUrl = directoryUrl ?? string.Empty;
        _callsign = GameSettings.SanitizeCallsign(callsign);
        byte clampedSquad = (byte)Math.Clamp((int)defaultSquadSize, 1, 4);
        _soloSquadSize = clampedSquad;
        _hostSquadSize = clampedSquad;
        _portText = defaultPort.ToString(CultureInfo.InvariantCulture);
        _hostMap = defaultMap;
        _directoryHint = string.IsNullOrWhiteSpace(_directoryUrl)
            ? "Public directory disabled (empty URL)"
            : $"Directory: {_directoryUrl}";
        PushMainMenuState();
    }

    public void SetStatus(string? message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusText = string.Empty;
            _statusIsError = false;
        }
        else
        {
            _statusText = message.Trim();
            _statusIsError = isError;
        }
        PushMainMenuState();
    }

    public void SetHostError(string? message)
    {
        _hostError = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        PushMainMenuState();
    }

    public void SetPauseContext(string contextLine)
    {
        _pauseContext = string.IsNullOrWhiteSpace(contextLine) ? "COMBAT ACTIVE" : contextLine;
        PushPauseState();
    }

    private void PushMainMenuState()
    {
        if (_thingUi is null)
        {
            return;
        }

        bool hasStatus = !string.IsNullOrEmpty(_statusText);
        bool hasHostErr = !string.IsNullOrEmpty(_hostError);
        string soloSquadStr = _soloSquadSize.ToString(CultureInfo.InvariantCulture);
        string hostSquadStr = _hostSquadSize.ToString(CultureInfo.InvariantCulture);
        string hostMapStr = _hostMap == ArenaMapKind.Desert ? "desert" : "sion";

        MainMenuCosmeticsState cosState = MainMenuCosmeticsState.Build(_entitlementSnapshot, _cosmetics);

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, MainMenuStateSchema, MainMenuStateKey, (ref MessagePack.MessagePackWriter w) =>
        {
            w.WriteArrayHeader(20 + MainMenuCosmeticsState.SchemaMembers.Length);
            w.Write(_callsign);
            w.Write(soloSquadStr);
            w.Write(_statusText);
            w.Write(hasStatus && !_statusIsError);
            w.Write(hasStatus && _statusIsError);
            w.Write(_hostPanelOpen);
            w.Write(_serverName);
            w.Write(_portText);
            w.Write(hostMapStr);
            w.Write(hostSquadStr);
            w.Write(_listPublic);
            w.Write(_directoryHint);
            w.Write(_hostError);
            w.Write(hasHostErr);
            w.Write(_customizePanelOpen);
            w.Write(_previewChassisId);
            w.Write(ToOptionValue(_cosmetics.LiveryId));
            w.Write(ToOptionValue(_cosmetics.DorsalBoltOnId));
            w.Write(ToOptionValue(_cosmetics.ShoulderBoltOnId));
            w.Write(ToOptionValue(_cosmetics.PodAccentId));
            MainMenuCosmeticsState.WriteMembers(ref w, cosState);
        });
    }

    private void PushPauseState()
    {
        if (_thingUi is null)
        {
            return;
        }

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, PauseStateSchema, PauseStateKey, (ref MessagePack.MessagePackWriter w) =>
        {
            w.WriteArrayHeader(1);
            w.Write(_pauseContext);
        });
    }

    private void OnMainMenuTextBlurred(string nodeId, string text)
    {
        string raw = text ?? string.Empty;
        switch (nodeId)
        {
            case "mm_callsign":
            {
                string sanitized = GameSettings.SanitizeCallsign(raw);
                bool stateChanged = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, sanitized, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _callsign = sanitized;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _thingUi?.ResetActiveSurfaceDrafts();
                }
                CallsignChanged?.Invoke(sanitized);
                break;
            }
            case "mm_server_name":
            {
                string trimmed = string.IsNullOrWhiteSpace(raw) ? "Rust to Dust" : raw.Trim();
                if (trimmed.Length > 48) trimmed = trimmed[..48];
                bool stateChanged = !string.Equals(_serverName, trimmed, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _serverName = trimmed;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _thingUi?.ResetActiveSurfaceDrafts();
                }
                break;
            }
            case "mm_port":
            {
                string trimmed = raw.Trim();
                if (trimmed.Length > 5) trimmed = trimmed[..5];
                bool stateChanged = !string.Equals(_portText, trimmed, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _portText = trimmed;
                    PushMainMenuState();
                }
                if (draftDiverged)
                {
                    _thingUi?.ResetActiveSurfaceDrafts();
                }
                break;
            }
        }
    }

    private CommandResult HandleMainMenuCommand(CommandInvocation inv)
    {
        ApplyCapturedCallsignIfPresent(inv, notifyChanged: inv.Command == "mm_submit_callsign");

        switch (inv.Command)
        {
            case "mm_submit_callsign":
                PushMainMenuState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_select_solo_squad":
            {
                if (TryGetCapturedChoice(inv, "mm_solo_squad", out string? choice) &&
                    byte.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
                {
                    byte clamped = (byte)Math.Clamp((int)sq, 1, 4);
                    _soloSquadSize = clamped;
                    _hostSquadSize = clamped;
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_play_sion":
                PlaySoloRequested?.Invoke(ArenaMapKind.Sion, _callsign, _soloSquadSize);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_play_desert":
                PlaySoloRequested?.Invoke(ArenaMapKind.Desert, _callsign, _soloSquadSize);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_browser":
                ServerBrowserRequested?.Invoke(_callsign);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_toggle_host":
                SetHostPanelOpen(!_hostPanelOpen);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_toggle_customize":
                SetCustomizePanelOpen(!_customizePanelOpen);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_select_cos_chassis":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_chassis", out string? chChoice) &&
                    !string.IsNullOrWhiteSpace(chChoice) &&
                    Catalog.ChassisById.TryGetValue(chChoice.Trim(), out ChassisSpec? spec))
                {
                    _previewChassisId = spec.Id;
                    PushMainMenuState();
                    PreviewChassisChanged?.Invoke(_previewChassisId);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_livery":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_livery", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.Livery, FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_dorsal":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_dorsal", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.DorsalBoltOn, FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_shoulder":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_shoulder", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.ShoulderBoltOn, FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_cos_pod":
            {
                if (TryGetCapturedChoice(inv, "mm_cos_pod", out string? choice))
                {
                    ApplyCosmeticSlotSelection(CosmeticSlot.PodAccent, FromOptionValue(choice));
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_cos_reset":
                if (!Equals(_cosmetics, CosmeticLoadout.Default))
                {
                    _cosmetics = CosmeticLoadout.Default;
                    PushMainMenuState();
                    CosmeticsChanged?.Invoke(_cosmetics);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_cos_link_or_refresh":
                if (_entitlementSnapshot.IsLinked)
                {
                    RefreshBifrostRequested?.Invoke();
                }
                else
                {
                    LinkBifrostRequested?.Invoke();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_shop":
                OpenBifrostShopRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_unlink":
                UnlinkBifrostRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_open":
                OpenClaimVerificationUrlRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_copy":
                CopyClaimCodeRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_claim_cancel":
                CancelBifrostLinkRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_cos_close":
                SetCustomizePanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_settings":
                _hostPanelOpen = false;
                _customizePanelOpen = false;
                PushMainMenuState();
                SettingsRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "mm_quit":
                QuitRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "mm_select_host_map":
            {
                if (TryGetCapturedChoice(inv, "mm_host_map", out string? mapChoice))
                {
                    _hostMap = string.Equals(mapChoice, "desert", StringComparison.OrdinalIgnoreCase)
                        ? ArenaMapKind.Desert
                        : ArenaMapKind.Sion;
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_select_host_squad":
            {
                if (TryGetCapturedChoice(inv, "mm_host_squad", out string? sqChoice) &&
                    byte.TryParse(sqChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
                {
                    _hostSquadSize = (byte)Math.Clamp((int)sq, 1, 4);
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_toggle_list_public":
            {
                if (TryGetCapturedBool(inv, "mm_list_public", out bool val))
                {
                    _listPublic = val;
                    PushMainMenuState();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_submit_host_field":
            {
                ApplyCapturedHostFields(inv);
                PushMainMenuState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_launch_host":
            {
                ApplyCapturedHostFields(inv);
                if (!int.TryParse(_portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
                    port is < 1 or > 65535)
                {
                    SetHostError("UDP port must be between 1 and 65535.");
                    return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
                }

                string serverName = string.IsNullOrWhiteSpace(_serverName) ? "Rust to Dust" : _serverName.Trim();
                SetHostError(null);
                HostLobbyRequested?.Invoke(port, serverName, _hostMap, _listPublic, _callsign, _hostSquadSize);
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);
            }

            case "mm_cancel_host":
                SetHostPanelOpen(false);
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            default:
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
        }
    }

    private CommandResult HandlePauseCommand(CommandInvocation inv)
    {
        switch (inv.Command)
        {
            case "pause_resume":
                ResumeRequested?.Invoke();
                break;
            case "pause_settings":
                SettingsRequested?.Invoke();
                break;
            case "pause_main_menu":
                ReturnToMainMenuRequested?.Invoke();
                break;
            case "pause_quit":
                QuitRequested?.Invoke();
                break;
        }
        return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
    }

    private void ApplyCosmeticSlotSelection(CosmeticSlot slot, string id)
    {
        CosmeticLoadout next = CosmeticCatalog.Sanitize(_cosmetics.WithSlot(slot, id));
        if (!Equals(_cosmetics, next))
        {
            _cosmetics = next;
            PushMainMenuState();
            CosmeticsChanged?.Invoke(_cosmetics);
        }
    }

    private void ApplyCapturedCallsignIfPresent(CommandInvocation inv, bool notifyChanged)
    {
        if (TryGetCapturedText(inv, "mm_callsign", out string? raw))
        {
            string sanitized = GameSettings.SanitizeCallsign(raw);
            bool changed = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
            _callsign = sanitized;
            if (changed)
            {
                PushMainMenuState();
            }
            if (changed || notifyChanged)
            {
                CallsignChanged?.Invoke(sanitized);
            }
        }
    }

    private void ApplyCapturedHostFields(CommandInvocation inv)
    {
        if (TryGetCapturedText(inv, "mm_server_name", out string? rawName))
        {
            string trimmed = string.IsNullOrWhiteSpace(rawName) ? "Rust to Dust" : rawName.Trim();
            if (trimmed.Length > 48) trimmed = trimmed[..48];
            _serverName = trimmed;
        }
        if (TryGetCapturedText(inv, "mm_port", out string? rawPort))
        {
            string trimmed = (rawPort ?? string.Empty).Trim();
            if (trimmed.Length > 5) trimmed = trimmed[..5];
            _portText = trimmed;
        }
        if (TryGetCapturedChoice(inv, "mm_host_map", out string? mapChoice))
        {
            _hostMap = string.Equals(mapChoice, "desert", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Desert
                : ArenaMapKind.Sion;
        }
        if (TryGetCapturedChoice(inv, "mm_host_squad", out string? sqChoice) &&
            byte.TryParse(sqChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
        {
            _hostSquadSize = (byte)Math.Clamp((int)sq, 1, 4);
        }
        if (TryGetCapturedBool(inv, "mm_list_public", out bool listPub))
        {
            _listPublic = listPub;
        }
    }

    private static bool TryGetCapturedText(CommandInvocation inv, string nodeId, out string? value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is TextValue tv)
            {
                value = tv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetCapturedChoice(CommandInvocation inv, string nodeId, out string? value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is ChoiceValue cv)
            {
                value = cv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetCapturedBool(CommandInvocation inv, string nodeId, out bool value)
    {
        for (int i = 0; i < inv.Captured.Length; i++)
        {
            if (string.Equals(inv.Captured[i].Node, nodeId, StringComparison.Ordinal) &&
                inv.Captured[i].Value is BoolValue bv)
            {
                value = bv.Value;
                return true;
            }
        }
        value = false;
        return false;
    }

    private static SurfaceDocument BuildMainMenuSurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, MainMenuStateSchema, MainMenuStateKey);

        var leftPanel = ImperialPanel(
            "mm_panel",
            ImperialThingPalette.OrangeCol,
            new ThingNode[]
            {
                Label("mm_sector", "IMPERIAL ORBITAL INSERTION  •  SECTOR 01", "caption_gold"),
                Label("mm_title", "RUST TO DUST", "title"),
                Label("mm_sub", "SION 3KM ALPINE ARENA  •  BROKKR COMBAT CHASSIS", "subtitle"),
                Divider("mm_div1"),

                Row("mm_call_row", new ThingNode[]
                {
                    FixedLabel("mm_call_lbl", "CALLSIGN", 82.0, "body_muted"),
                    TextInputField("mm_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "mm_submit_callsign")
                }, gap: 10.0),

                Row("mm_sq_row", new ThingNode[]
                {
                    FixedLabel("mm_sq_lbl", "SQUAD MODE", 82.0, "body_muted"),
                    SelectField("mm_solo_squad", SquadOptions, st, "solo_squad", "mm_select_solo_squad")
                }, gap: 10.0),

                Divider("mm_div2"),

                ImperialButton("mm_btn_sion", "PLAY SOLO — SION", "mm_play_sion", ImperialThingPalette.OliveCol, minHeight: 35.0),
                ImperialButton("mm_btn_desert", "PLAY SOLO — DESERT", "mm_play_desert", ImperialThingPalette.OrangeCol, minHeight: 35.0),
                ImperialButton("mm_btn_browser", "SERVER BROWSER", "mm_browser", ImperialThingPalette.CyanCol, minHeight: 35.0),
                ImperialButton("mm_btn_host", "HOST MATCH", "mm_toggle_host", ImperialThingPalette.GoldCol, minHeight: 35.0),
                ImperialButton("mm_customize", "CUSTOMIZE RIG", "mm_toggle_customize", ImperialThingPalette.GoldCol, minHeight: 35.0),
                ImperialButton("mm_btn_settings", "SETTINGS", "mm_settings", ImperialThingPalette.CyanCol, minHeight: 35.0),

                Divider("mm_div3"),

                ImperialButton("mm_btn_quit", "QUIT", "mm_quit", ImperialThingPalette.RedCol, minHeight: 32.0, textStyle: "button_sm"),

                BoundLabel("mm_status_info", st, "status_text", "caption_cyan", wrap: true, visible: StateBindBool(st, "show_status_info")),
                BoundLabel("mm_status_err", st, "status_text", "caption_red", wrap: true, visible: StateBindBool(st, "show_status_error")),

                Label("mm_footer", "Data: swisstopo 3km Sion  |  CultNet QUIC 3076", "caption_muted")
            },
            gap: 8.0,
            padH: 20.0,
            padV: 14.0,
            bgAlpha: 232,
            borderWidth: 2.0,
            cornerLen: 18.0,
            width: Px(410.0));

        var hostPanel = ImperialPanel(
            "mm_host_panel",
            ImperialThingPalette.GoldCol,
            new ThingNode[]
            {
                Label("mm_host_hdr", "HOST PRE-MATCH LOBBY", "heading_gold"),
                Divider("mm_host_div"),

                Row("mm_srv_row", new ThingNode[]
                {
                    FixedLabel("mm_srv_lbl", "SERVER NAME", 106.0, "caption"),
                    TextInputField("mm_server_name", "Server Name", StateBindText(st, "server_name"), "mm_submit_host_field")
                }, gap: 8.0),

                Row("mm_port_row", new ThingNode[]
                {
                    FixedLabel("mm_port_lbl", "UDP PORT", 106.0, "caption"),
                    TextInputField("mm_port", "3076", StateBindText(st, "port"), "mm_submit_host_field")
                }, gap: 8.0),

                Row("mm_map_row", new ThingNode[]
                {
                    FixedLabel("mm_map_lbl", "DROP ZONE", 106.0, "caption"),
                    SelectField("mm_host_map", MapOptions, st, "host_map", "mm_select_host_map")
                }, gap: 8.0),

                Row("mm_hsq_row", new ThingNode[]
                {
                    FixedLabel("mm_hsq_lbl", "SQUAD MODE", 106.0, "caption"),
                    SelectField("mm_host_squad", SquadOptions, st, "host_squad", "mm_select_host_squad")
                }, gap: 8.0),

                ToggleRow("mm_list_public", "List on Public Directory", st, "list_public", "mm_toggle_list_public", "body"),

                BoundLabel("mm_dir_hint", st, "directory_hint", "caption_muted", wrap: true),
                BoundLabel("mm_host_err", st, "host_error", "caption_red", wrap: true, visible: StateBindBool(st, "show_host_error")),

                Row("mm_host_btns", new ThingNode[]
                {
                    ImperialButton("mm_btn_launch", "LAUNCH LOBBY", "mm_launch_host", ImperialThingPalette.OliveCol, minHeight: 34.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("mm_btn_cancel", "CANCEL", "mm_cancel_host", ImperialThingPalette.BorderCol, minHeight: 34.0, textStyle: "button_sm")
                }, gap: 8.0)
            },
            gap: 10.0,
            padH: 18.0,
            padV: 16.0,
            bgAlpha: 237,
            borderWidth: 1.5,
            cornerLen: 16.0,
            width: Px(420.0),
            margin: Pad(top: 64.0, right: 0.0, bottom: 0.0, left: 0.0),
            visible: StateBindBool(st, "show_host_panel"));

        var customizePanel = ImperialPanel(
            "mm_customize_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                Label("mm_cos_hdr", "CUSTOMIZE RIG  •  HANGAR PREVIEW", "heading_cyan_md"),
                Label("mm_cos_pledge", "Visual only — zero armor, weapon, mass, or radar stats. Solo unlocked; online matches verify Bifrost ownership.", "caption_olive", wrap: true),
                Divider("mm_cos_div1"),

                Row("mm_cos_ch_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_ch_lbl", "PREVIEW CHASSIS", 122.0, "caption"),
                    SelectField("mm_cos_chassis", ChassisPreviewOptions, st, "cos_chassis", "mm_select_cos_chassis")
                }, gap: 8.0),

                Row("mm_cos_liv_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_liv_lbl", "PAINT LIVERY", 122.0, "caption"),
                    SelectField("mm_cos_livery", LiveryOptions, st, "cos_livery", "mm_select_cos_livery")
                }, gap: 8.0),

                Row("mm_cos_dor_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_dor_lbl", "DORSAL BOLT-ON", 122.0, "caption"),
                    SelectField("mm_cos_dorsal", DorsalBoltOnOptions, st, "cos_dorsal", "mm_select_cos_dorsal")
                }, gap: 8.0),

                Row("mm_cos_sh_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_sh_lbl", "SHOULDER BOLT-ON", 122.0, "caption"),
                    SelectField("mm_cos_shoulder", ShoulderBoltOnOptions, st, "cos_shoulder", "mm_select_cos_shoulder")
                }, gap: 8.0),

                Row("mm_cos_pod_row", new ThingNode[]
                {
                    FixedLabel("mm_cos_pod_lbl", "DROP POD ACCENT", 122.0, "caption"),
                    SelectField("mm_cos_pod", PodAccentOptions, st, "cos_pod", "mm_select_cos_pod")
                }, gap: 8.0),

                BoundLabel("mm_cos_sel_owned", st, "cos_selection_summary", "caption_olive", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_sel_owned")),
                BoundLabel("mm_cos_sel_unowned", st, "cos_selection_summary", "caption_orange", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_sel_unowned")),

                Divider("mm_cos_div2"),
                BoundLabel("mm_cos_acct_summary", st, "cos_account_summary", "caption_light", wrap: true, maxLines: 2),

                Row("mm_cos_bifrost_btns", new ThingNode[]
                {
                    ImperialBoundButton("mm_cos_link_or_refresh", st, "cos_link_btn_text", "mm_cos_link_or_refresh", ImperialThingPalette.CyanCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0, enabled: StateBindBool(st, "cos_can_network_action")),
                    ImperialButton("mm_cos_shop", "BIFROST SHOP", "mm_cos_shop", ImperialThingPalette.GoldCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0),
                    ImperialButton("mm_cos_unlink", "UNLINK", "mm_cos_unlink", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_xs", visible: StateBindBool(st, "cos_is_linked"))
                }, gap: 6.0, visible: StateBindBool(st, "show_cos_idle_actions")),

                Col("mm_cos_claim_box", new ThingNode[]
                {
                    BoundLabel("mm_cos_claim_code", st, "cos_claim_code_text", "heading_gold", wrap: true),
                    BoundLabel("mm_cos_claim_url", st, "cos_claim_url_text", "caption_muted", wrap: true, maxLines: 2),
                    Row("mm_cos_claim_btns", new ThingNode[]
                    {
                        ImperialButton("mm_cos_claim_open", "OPEN LINK", "mm_cos_claim_open", ImperialThingPalette.CyanCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0),
                        ImperialButton("mm_cos_claim_copy", "COPY CODE", "mm_cos_claim_copy", ImperialThingPalette.OliveCol, minHeight: 30.0, textStyle: "button_xs", grow: 1.0),
                        ImperialButton("mm_cos_claim_cancel", "CANCEL", "mm_cos_claim_cancel", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_xs")
                    }, gap: 6.0)
                }, gap: 5.0, visible: StateBindBool(st, "show_cos_claim_panel")),

                BoundLabel("mm_cos_auth_info", st, "cos_auth_status", "caption_cyan", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_auth_info")),
                BoundLabel("mm_cos_auth_err", st, "cos_auth_status", "caption_red", wrap: true, maxLines: 2, visible: StateBindBool(st, "show_cos_auth_error")),

                Label("mm_cos_note", "Livery & bolt-ons carry across chassis swaps in-match. Discarded wrecks revert to stripped salvage.", "caption_muted", wrap: true),

                Row("mm_cos_btns", new ThingNode[]
                {
                    ImperialButton("mm_cos_reset", "RESET TO STOCK", "mm_cos_reset", ImperialThingPalette.OrangeCol, minHeight: 32.0, textStyle: "button_sm", grow: 1.0),
                    ImperialButton("mm_cos_close", "DONE", "mm_cos_close", ImperialThingPalette.OliveCol, minHeight: 32.0, textStyle: "button_sm")
                }, gap: 8.0)
            },
            gap: 7.0,
            padH: 18.0,
            padV: 12.0,
            bgAlpha: 237,
            borderWidth: 1.5,
            cornerLen: 16.0,
            width: Px(420.0),
            margin: Pad(top: 12.0, right: 0.0, bottom: 0.0, left: 0.0),
            visible: StateBindBool(st, "show_customize_panel"));

        var root = Row(
            "mm_root",
            new ThingNode[] { leftPanel, hostPanel, customizePanel },
            gap: 22.0,
            padding: Pad(top: 36.0, right: 48.0, bottom: 20.0, left: 48.0),
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignStart());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "main_menu",
            version: 1,
            title: "Rust to Dust — Main Menu",
            root: root,
            commands: new[]
            {
                Cmd("mm_submit_callsign", "mm_callsign"),
                Cmd("mm_select_solo_squad", "mm_solo_squad"),
                Cmd("mm_play_sion", "mm_callsign"),
                Cmd("mm_play_desert", "mm_callsign"),
                Cmd("mm_browser", "mm_callsign"),
                Cmd("mm_toggle_host", "mm_callsign"),
                Cmd("mm_toggle_customize", "mm_callsign"),
                Cmd("mm_select_cos_chassis", "mm_cos_chassis"),
                Cmd("mm_select_cos_livery", "mm_cos_livery"),
                Cmd("mm_select_cos_dorsal", "mm_cos_dorsal"),
                Cmd("mm_select_cos_shoulder", "mm_cos_shoulder"),
                Cmd("mm_select_cos_pod", "mm_cos_pod"),
                Cmd("mm_cos_reset"),
                Cmd("mm_cos_link_or_refresh"),
                Cmd("mm_cos_shop"),
                Cmd("mm_cos_unlink"),
                Cmd("mm_cos_claim_open"),
                Cmd("mm_cos_claim_copy"),
                Cmd("mm_cos_claim_cancel"),
                Cmd("mm_cos_close"),
                Cmd("mm_settings", "mm_callsign"),
                Cmd("mm_quit"),
                Cmd("mm_select_host_map", "mm_host_map"),
                Cmd("mm_select_host_squad", "mm_host_squad"),
                Cmd("mm_toggle_list_public", "mm_list_public"),
                Cmd("mm_submit_host_field", "mm_server_name", "mm_port"),
                Cmd("mm_launch_host", "mm_callsign", "mm_server_name", "mm_port", "mm_host_map", "mm_host_squad", "mm_list_public"),
                Cmd("mm_cancel_host")
            });
    }

    private static SurfaceDocument BuildPauseSurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, PauseStateSchema, PauseStateKey);

        var panel = ImperialPanel(
            "pause_panel",
            ImperialThingPalette.OrangeCol,
            new ThingNode[]
            {
                CenteredLabel("pause_title", LiteralText("TACTICAL PAUSE  •  [ESC]"), "heading_orange"),
                CenteredLabel("pause_ctx", StateBindText(st, "context"), "caption"),
                Divider("pause_div"),
                ImperialButton("pause_btn_resume", "RESUME", "pause_resume", ImperialThingPalette.OliveCol, minHeight: 36.0),
                ImperialButton("pause_btn_settings", "SETTINGS", "pause_settings", ImperialThingPalette.CyanCol, minHeight: 36.0),
                ImperialButton("pause_btn_menu", "RETURN TO MAIN MENU", "pause_main_menu", ImperialThingPalette.OrangeCol, minHeight: 36.0),
                ImperialButton("pause_btn_quit", "QUIT", "pause_quit", ImperialThingPalette.RedCol, minHeight: 34.0, textStyle: "button_sm")
            },
            gap: 10.0,
            padH: 20.0,
            padV: 18.0,
            bgAlpha: 240,
            borderWidth: 2.0,
            cornerLen: 16.0,
            width: Px(380.0));

        var scrim = Col(
            "pause_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(ImperialThingPalette.ScrimCol, null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "pause_overlay",
            version: 1,
            title: "Tactical Pause",
            root: scrim,
            commands: new[]
            {
                Cmd("pause_resume"),
                Cmd("pause_settings"),
                Cmd("pause_main_menu"),
                Cmd("pause_quit")
            });
    }
}
