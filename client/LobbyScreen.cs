using System;
using System.Globalization;
using GameCult.Thing.Contract;
using Godot;
using MessagePack;
using RustToDust.Core;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

/// <summary>
/// Authoritative pre-match orbital lobby overlay (<see cref="MatchPhase.Lobby"/>)
/// rendered via Thing 2 (<c>thing-ffi</c>) on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class LobbyScreen : Godot.Node
{
    public static readonly string LobbySurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "lobby");

    private const string LobbyStateSchema = "rtd.lobby.state.v1";
    private const string LobbyStateKey = "rtd:state:lobby";
    private const string LobbySlotSchema = "rtd.lobby_slot.state.v1";
    private const string LobbySlotKeyPrefix = "rtd:state:lobby_slot:";

    private static readonly string[] LobbyStateMembers =
    {
        "mode_badge",
        "mode_cyan",
        "mode_orange",
        "mode_red",
        "countdown_text",
        "cd_cyan",
        "cd_gold",
        "cd_orange",
        "cd_red",
        "roster_summary",
        "map_val",
        "map_label",
        "seed_text",
        "squad_val",
        "squad_label",
        "weather_val",
        "weather_label",
        "weather_summary",
        "authority_note",
        "is_host",
        "is_not_host",
        "switch_squad_text",
        "can_switch_squad",
        "ready_text",
        "can_ready",
        "ready_on",
        "ready_off",
        "launch_text",
        "show_launch",
        "net_status",
        "selected_callsign",
        "selected_role_tag",
        "selected_weapon_tag",
        "selected_sig_tag",
        "selected_quip",
        "has_dossier",
        "aim_val",
        "agg_val",
        "col_val",
        "grd_val",
        "crf_val",
        "aim_0", "aim_1", "aim_2", "aim_3", "aim_4", "aim_5", "aim_6", "aim_7",
        "agg_0", "agg_1", "agg_2", "agg_3", "agg_4", "agg_5", "agg_6", "agg_7",
        "col_0", "col_1", "col_2", "col_3", "col_4", "col_5", "col_6", "col_7",
        "grd_0", "grd_1", "grd_2", "grd_3", "grd_4", "grd_5", "grd_6", "grd_7",
        "crf_0", "crf_1", "crf_2", "crf_3", "crf_4", "crf_5", "crf_6", "crf_7"
    };

    private static readonly string[] LobbySlotMembers =
    {
        "key",
        "slot_label",
        "squad_badge",
        "sq_0",
        "sq_1",
        "sq_2",
        "sq_3",
        "sq_4",
        "sq_5",
        "sq_muted",
        "name",
        "name_light",
        "name_white",
        "name_muted",
        "role_badge",
        "role_gold",
        "role_cyan",
        "role_muted",
        "ready_badge",
        "ready_olive",
        "ready_orange",
        "ready_muted",
        "is_local",
        "is_other_human",
        "is_bot",
        "is_selected",
        "role_short"
    };

    private static readonly Rgba[] SquadPalette =
    {
        new(0x52, 0xE3, 0xA8, 0xFF),
        ImperialThingPalette.CyanCol,
        ImperialThingPalette.GoldCol,
        ImperialThingPalette.OrangeCol,
        ImperialThingPalette.OliveCol,
        new(0xD6, 0x7C, 0xFF, 0xFF)
    };

    private static readonly SelectOption[] MapOptions =
    {
        new("sion", "SION (3KM ALPINE)"),
        new("desert", "DESERT RING")
    };

    private static readonly SelectOption[] SquadOptions =
    {
        new("1", "FFA (1)"),
        new("2", "DUO (2)"),
        new("3", "TRIO (3)"),
        new("4", "QUAD (4)")
    };

    private static readonly SelectOption[] WeatherOptions =
    {
        new("0", "LIVE SION (SIO)"),
        new("1", "CLEAR ALPINE"),
        new("2", "STORM BREAK"),
        new("3", "OVERCAST FOG"),
        new("4", "RAIN STORM"),
        new("5", "SNOW SQUALL"),
        new("6", "NIGHT CLEAR"),
        new("7", "GOLDEN HOUR")
    };

    private readonly struct SlotSnapshot : IEquatable<SlotSnapshot>
    {
        public readonly string Key;
        public readonly string SlotLabel;
        public readonly string SquadBadge;
        public readonly int SquadColorIdx;
        public readonly string Name;
        public readonly int NameStyle;
        public readonly string RoleBadge;
        public readonly int RoleStyle;
        public readonly string ReadyBadge;
        public readonly int ReadyStyle;
        public readonly int FrameKind;
        public readonly string RoleShortTag;
        public readonly bool HasBotDossier;
        public readonly bool IsSelected;

        public SlotSnapshot(
            string key,
            string slotLabel,
            string squadBadge,
            int squadColorIdx,
            string name,
            int nameStyle,
            string roleBadge,
            int roleStyle,
            string readyBadge,
            int readyStyle,
            int frameKind,
            string roleShortTag = "",
            bool hasBotDossier = false,
            bool isSelected = false)
        {
            Key = key;
            SlotLabel = slotLabel;
            SquadBadge = squadBadge;
            SquadColorIdx = squadColorIdx;
            Name = name;
            NameStyle = nameStyle;
            RoleBadge = roleBadge;
            RoleStyle = roleStyle;
            ReadyBadge = readyBadge;
            ReadyStyle = readyStyle;
            FrameKind = frameKind;
            RoleShortTag = roleShortTag;
            HasBotDossier = hasBotDossier;
            IsSelected = isSelected;
        }

        public bool Equals(SlotSnapshot other) =>
            Key == other.Key &&
            SlotLabel == other.SlotLabel &&
            SquadBadge == other.SquadBadge &&
            SquadColorIdx == other.SquadColorIdx &&
            Name == other.Name &&
            NameStyle == other.NameStyle &&
            RoleBadge == other.RoleBadge &&
            RoleStyle == other.RoleStyle &&
            ReadyBadge == other.ReadyBadge &&
            ReadyStyle == other.ReadyStyle &&
            FrameKind == other.FrameKind &&
            RoleShortTag == other.RoleShortTag &&
            HasBotDossier == other.HasBotDossier &&
            IsSelected == other.IsSelected;
    }

    private readonly SlotSnapshot[] _lastSlots = new SlotSnapshot[MatchState.ContenderCount];
    private bool _slotsInitialized;

    private ThingUiLayer? _thingUi;
    private bool _visible;
    private IClientArenaSession? _activeSession;

    private int? _lastSyncedSeed;
    private byte? _lastSyncedMap;
    private byte? _lastSyncedSquadSize;
    private byte? _lastSyncedWeather;

    private string _modeBadge = "SOLO";
    private int _modeColor; // 0=cyan, 1=orange, 2=red
    private string _countdownText = "PRE-MATCH STANDBY";
    private int _countdownColor; // 0=cyan, 1=gold, 2=orange, 3=red
    private string _rosterSummary = "HUMANS: 1/12  •  READY: 0/1  •  AI BACKFILL: 11";
    private string _mapVal = "sion";
    private string _mapLabel = "SION (3KM ALPINE)";
    private string _seedText = "42";
    private string _squadVal = "3";
    private string _squadLabel = "TRIO (3)";
    private string _weatherVal = "0";
    private string _weatherLabel = "LIVE SION (SIO)";
    private string _weatherSummary = "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss";
    private string _authorityNote = "HOST AUTHORITY: You control drop zone, seed, squad mode, and forced launch.";
    private bool _isHost;
    private string _switchSquadText = "SWITCH SQUAD  [SQ 1]";
    private bool _canSwitchSquad = true;
    private string _readyText = "READY UP";
    private bool _canReady = true;
    private bool _localReady;
    private string _launchText = "LAUNCH DROP";
    private bool _showLaunch;
    private string _netStatus = string.Empty;
    private int _selectedSlotIndex = -1;
    private string _selectedCallsign = string.Empty;
    private string _selectedRoleTag = string.Empty;
    private string _selectedWeaponTag = string.Empty;
    private string _selectedSigTag = string.Empty;
    private string _selectedQuip = string.Empty;
    private bool _hasSelectedDossier;
    private int _aimStat;
    private int _aggroStat;
    private int _coolStat;
    private int _greedStat;
    private int _craftStat;
    private bool _stateDirty = true;

    public event Action? LeaveRequested;

    public bool IsTextInputFocused =>
        _visible && (_thingUi?.IsSurfaceTextInputFocused(LobbySurfaceKey) ?? false);

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));

        _thingUi.RegisterSchema(LobbyStateSchema, LobbyStateMembers);
        _thingUi.RegisterSchema(LobbySlotSchema, LobbySlotMembers);

        _thingUi.RegisterSurface(BuildLobbySurface(), HandleLobbyCommand, OnLobbyTextBlurred);
        EnsureDefaultSlotsInitialized();
        PushLobbyState(force: true);

        if (_visible)
        {
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, LobbySurfaceKey, isModal: true);
        }
    }

    public void SetLobbyVisible(bool visible)
    {
        _visible = visible;
        if (!visible)
        {
            _activeSession = null;
            _lastSyncedSeed = null;
            _lastSyncedMap = null;
            _lastSyncedSquadSize = null;
            _lastSyncedWeather = null;
            _thingUi?.ClearSurface(LobbySurfaceKey);
            return;
        }

        if (_thingUi is not null)
        {
            EnsureDefaultSlotsInitialized();
            PushLobbyState(force: true);
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, LobbySurfaceKey, isModal: true);
        }
    }

    public void SetWeatherTelemetrySummary(string summary)
    {
        string next = string.IsNullOrWhiteSpace(summary)
            ? "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss"
            : summary;
        if (!string.Equals(_weatherSummary, next, StringComparison.Ordinal))
        {
            _weatherSummary = next;
            _stateDirty = true;
            PushLobbyState();
        }
    }

    public void Sync(IClientArenaSession session)
    {
        _activeSession = session;
        var net = session.ConnectionStatus;
        var lobby = session.LobbyState;

        string nextModeBadge = net.Mode switch
        {
            NetworkMode.ListenHost => net.StateLabel,
            NetworkMode.RemoteClient => net.Connected
                ? $"CONNECTED  •  PING {net.PingMs} ms"
                : (net.LastError is not null ? $"DISCONNECTED: {net.LastError}" : "CONNECTING TO LOBBY..."),
            _ => "SOLO"
        };
        int nextModeColor = net.LastError is not null ? 2 : (net.Connected ? 0 : 1);
        SetField(ref _modeBadge, nextModeBadge);
        SetField(ref _modeColor, nextModeColor);

        if (lobby is null)
        {
            SetField(ref _countdownText, net.LastError is not null
                ? $"CONNECTION LOST — {net.LastError}"
                : "ESTABLISHING QUIC UPLINK TO SERVER LOBBY...");
            SetField(ref _countdownColor, net.LastError is not null ? 3 : 2);
            SetField(ref _rosterSummary, "Awaiting authoritative lobby roster...");
            SetField(ref _canReady, false);
            SetField(ref _canSwitchSquad, false);
            SetField(ref _showLaunch, false);
            SetField(ref _isHost, false);
            SetField(ref _authorityNote, "Waiting for server snapshot...");
            SetField(ref _netStatus, net.StateLabel);
            PushLobbyState();
            return;
        }

        int localId = session.LocalContenderId;
        bool isHost = lobby.HostSlotId.HasValue && lobby.HostSlotId.Value == localId;
        bool localReady = false;
        byte localSquadId = 0;
        int humanCount = 0;
        int readyCount = 0;
        int aiCount = 0;
        byte squadSize = (byte)Math.Clamp((int)lobby.SquadSize, 1, 4);
        int firstBotDossierSlot = -1;
        int prevSelected = _selectedSlotIndex;

        for (int i = 0; i < MatchState.ContenderCount; i++)
        {
            if (i < lobby.Slots.Count)
            {
                var slot = lobby.Slots[i];
                bool isLocalSlot = slot.SlotId == localId;
                bool isHostSlot = lobby.HostSlotId.HasValue && slot.SlotId == lobby.HostSlotId.Value;
                if (isLocalSlot) localSquadId = slot.SquadId;

                string slotLabel = $"SLOT {slot.SlotId + 1:00}";
                string sqBadge = squadSize > 1 ? $"[SQ {slot.SquadId + 1}]" : "[FFA]";
                int sqColIdx = squadSize > 1 ? (slot.SquadId % SquadPalette.Length) : -1;

                if (slot.IsHuman)
                {
                    humanCount++;
                    if (slot.IsReady) readyCount++;
                    if (isLocalSlot) localReady = slot.IsReady;

                    string name = string.IsNullOrWhiteSpace(slot.Callsign) ? $"Pilot {slot.SlotId + 1}" : slot.Callsign;
                    string role = isHostSlot ? (isLocalSlot ? "[HOST / YOU]" : "[HOST]") : (isLocalSlot ? "[YOU]" : "[PILOT]");
                    string ready = slot.IsReady ? "[READY]" : "[WAIT]";

                    UpdateSlot(i, new SlotSnapshot(
                        key: $"{i:00}",
                        slotLabel: slotLabel,
                        squadBadge: sqBadge,
                        squadColorIdx: sqColIdx,
                        name: name,
                        nameStyle: isLocalSlot ? 0 : 1,
                        roleBadge: role,
                        roleStyle: isHostSlot ? 0 : 1,
                        readyBadge: ready,
                        readyStyle: slot.IsReady ? 0 : 1,
                        frameKind: isLocalSlot ? 0 : 1,
                        roleShortTag: string.Empty,
                        hasBotDossier: false,
                        isSelected: false));
                }
                else
                {
                    aiCount++;
                    string aiName = string.IsNullOrWhiteSpace(slot.Callsign) ? "AI BACKFILL" : slot.Callsign;
                    bool hasProfile = ContenderRoster.TryGetByCallsign(aiName, out var profile);
                    string roleShort = hasProfile ? profile.RoleShortTag : string.Empty;
                    string roleBadge = hasProfile ? $"[BOT {profile.RoleShortTag}]" : "[BOT]";
                    if (hasProfile && firstBotDossierSlot < 0)
                    {
                        firstBotDossierSlot = i;
                    }

                    UpdateSlot(i, new SlotSnapshot(
                        key: $"{i:00}",
                        slotLabel: slotLabel,
                        squadBadge: sqBadge,
                        squadColorIdx: sqColIdx,
                        name: aiName,
                        nameStyle: hasProfile ? 0 : 2,
                        roleBadge: roleBadge,
                        roleStyle: hasProfile ? 1 : 2,
                        readyBadge: "[ARMED]",
                        readyStyle: 2,
                        frameKind: 2,
                        roleShortTag: roleShort,
                        hasBotDossier: hasProfile,
                        isSelected: prevSelected == i && hasProfile));
                }
            }
        }

        int resolvedSelection = prevSelected;
        if (resolvedSelection < 0 ||
            resolvedSelection >= MatchState.ContenderCount ||
            !_lastSlots[resolvedSelection].HasBotDossier)
        {
            resolvedSelection = firstBotDossierSlot;
        }
        if (resolvedSelection != prevSelected)
        {
            _selectedSlotIndex = resolvedSelection;
            for (int i = 0; i < MatchState.ContenderCount; i++)
            {
                var snap = _lastSlots[i];
                bool shouldSelect = i == resolvedSelection && snap.HasBotDossier;
                if (snap.IsSelected != shouldSelect)
                {
                    UpdateSlot(i, new SlotSnapshot(
                        snap.Key, snap.SlotLabel, snap.SquadBadge, snap.SquadColorIdx,
                        snap.Name, snap.NameStyle, snap.RoleBadge, snap.RoleStyle,
                        snap.ReadyBadge, snap.ReadyStyle, snap.FrameKind,
                        snap.RoleShortTag, snap.HasBotDossier, shouldSelect));
                }
            }
        }
        RefreshSelectedDossier();

        SetField(ref _rosterSummary, $"HUMANS: {humanCount}/{MatchState.ContenderCount}   •   READY: {readyCount}/{Math.Max(1, humanCount)}   •   AI BACKFILL: {aiCount}");

        if (lobby.CountdownSeconds is float cd)
        {
            int ceilSec = Math.Max(1, (int)MathF.Ceiling(cd));
            SetField(ref _countdownText, $"ORBITAL INSERTION IN {ceilSec}...");
            SetField(ref _countdownColor, ceilSec <= 2 ? 2 : 1);
        }
        else
        {
            string readyHint = humanCount < lobby.MinHumansToAutoStart
                ? $"NEED {lobby.MinHumansToAutoStart} HUMANS FOR AUTO-LAUNCH"
                : "ALL PILOTS READY UP TO BEGIN DROP";
            SetField(ref _countdownText, isHost
                ? $"PRE-MATCH STANDBY  •  {readyHint}  (OR LAUNCH DROP)"
                : $"PRE-MATCH STANDBY  •  {readyHint}");
            SetField(ref _countdownColor, 0);
        }

        bool seedFocused = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(LobbySurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "lobby_seed", StringComparison.Ordinal);

        if (_lastSyncedMap != lobby.SelectedMap)
        {
            _lastSyncedMap = lobby.SelectedMap;
            bool isDesert = (ArenaMapKind)lobby.SelectedMap == ArenaMapKind.Desert;
            SetField(ref _mapVal, isDesert ? "desert" : "sion");
            SetField(ref _mapLabel, isDesert ? "DESERT RING" : "SION (3KM ALPINE)");
        }
        if (_lastSyncedSeed != lobby.SelectedSeed && (!seedFocused || !isHost))
        {
            _lastSyncedSeed = lobby.SelectedSeed;
            SetField(ref _seedText, lobby.SelectedSeed.ToString(CultureInfo.InvariantCulture));
        }
        if (_lastSyncedSquadSize != squadSize)
        {
            _lastSyncedSquadSize = squadSize;
            SetField(ref _squadVal, squadSize.ToString(CultureInfo.InvariantCulture));
            SetField(ref _squadLabel, squadSize switch { 1 => "FFA (1)", 2 => "DUO (2)", 3 => "TRIO (3)", _ => "QUAD (4)" });
        }
        if (_lastSyncedWeather != lobby.SelectedWeatherMode)
        {
            _lastSyncedWeather = lobby.SelectedWeatherMode;
            int idx = WeatherModeToOptionIndex((WeatherMode)lobby.SelectedWeatherMode);
            SetField(ref _weatherVal, idx.ToString(CultureInfo.InvariantCulture));
            SetField(ref _weatherLabel, WeatherOptions[idx].Label);
        }

        SetField(ref _isHost, isHost);
        SetField(ref _authorityNote, isHost
            ? "HOST AUTHORITY: You control drop zone, seed, squad mode, and forced launch."
            : "READ-ONLY: Only the match host can edit map, seed, squad mode, or force launch.");

        SetField(ref _canSwitchSquad, squadSize > 1);
        SetField(ref _switchSquadText, squadSize > 1
            ? $"SWITCH SQUAD  [SQ {localSquadId + 1}]"
            : "SWITCH SQUAD (FFA)");

        SetField(ref _canReady, true);
        SetField(ref _localReady, localReady);
        SetField(ref _readyText, localReady ? "READY [ON] — CLICK TO UNREADY" : "READY UP");

        SetField(ref _showLaunch, isHost);
        SetField(ref _launchText, lobby.ForceLaunched ? "LAUNCHING NOW..." : "LAUNCH DROP");
        SetField(ref _netStatus, $"{net.StateLabel}  •  MAP: {((ArenaMapKind)lobby.SelectedMap == ArenaMapKind.Sion ? "SION 3KM" : "DESERT RING")}  •  SEED {lobby.SelectedSeed}");

        PushLobbyState();
    }

    private void SetField(ref string field, string value)
    {
        if (!string.Equals(field, value, StringComparison.Ordinal))
        {
            field = value;
            _stateDirty = true;
        }
    }

    private void SetField(ref int field, int value)
    {
        if (field != value)
        {
            field = value;
            _stateDirty = true;
        }
    }

    private void SetField(ref bool field, bool value)
    {
        if (field != value)
        {
            field = value;
            _stateDirty = true;
        }
    }

    private void EnsureDefaultSlotsInitialized()
    {
        if (_slotsInitialized)
        {
            return;
        }
        _slotsInitialized = true;
        for (int i = 0; i < MatchState.ContenderCount; i++)
        {
            UpdateSlot(i, new SlotSnapshot(
                key: $"{i:00}",
                slotLabel: $"SLOT {i + 1:00}",
                squadBadge: "[SQ 1]",
                squadColorIdx: 0,
                name: "AI BACKFILL",
                nameStyle: 2,
                roleBadge: "[BOT]",
                roleStyle: 2,
                readyBadge: "[ARMED]",
                readyStyle: 2,
                frameKind: 2), force: true);
        }
    }

    private void UpdateSlot(int index, SlotSnapshot snap, bool force = false)
    {
        if (!force && _lastSlots[index].Equals(snap))
        {
            return;
        }
        _lastSlots[index] = snap;
        if (_thingUi is null)
        {
            return;
        }

        string recKey = $"{LobbySlotKeyPrefix}{snap.Key}";
        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, LobbySlotSchema, recKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(LobbySlotMembers.Length);
            WS(ref w, snap.Key);
            WS(ref w, snap.SlotLabel);
            WS(ref w, snap.SquadBadge);
            WB(ref w, snap.SquadColorIdx == 0);
            WB(ref w, snap.SquadColorIdx == 1);
            WB(ref w, snap.SquadColorIdx == 2);
            WB(ref w, snap.SquadColorIdx == 3);
            WB(ref w, snap.SquadColorIdx == 4);
            WB(ref w, snap.SquadColorIdx == 5);
            WB(ref w, snap.SquadColorIdx < 0);
            WS(ref w, snap.Name);
            WB(ref w, snap.NameStyle == 0);
            WB(ref w, snap.NameStyle == 1);
            WB(ref w, snap.NameStyle == 2);
            WS(ref w, snap.RoleBadge);
            WB(ref w, snap.RoleStyle == 0);
            WB(ref w, snap.RoleStyle == 1);
            WB(ref w, snap.RoleStyle == 2);
            WS(ref w, snap.ReadyBadge);
            WB(ref w, snap.ReadyStyle == 0);
            WB(ref w, snap.ReadyStyle == 1);
            WB(ref w, snap.ReadyStyle == 2);
            WB(ref w, snap.FrameKind == 0);
            WB(ref w, snap.FrameKind == 1);
            WB(ref w, snap.FrameKind == 2);
            WB(ref w, snap.IsSelected);
            WS(ref w, snap.RoleShortTag);
            if (written != LobbySlotMembers.Length)
            {
                throw new InvalidOperationException($"LobbySlot state mismatch: wrote {written}, schema {LobbySlotMembers.Length}.");
            }
        });
    }

    private void RefreshSelectedDossier()
    {
        if (_selectedSlotIndex >= 0 &&
            _selectedSlotIndex < MatchState.ContenderCount &&
            _lastSlots[_selectedSlotIndex].HasBotDossier &&
            ContenderRoster.TryGetByCallsign(_lastSlots[_selectedSlotIndex].Name, out var profile))
        {
            SetField(ref _hasSelectedDossier, true);
            SetField(ref _selectedCallsign, profile.Callsign.ToUpperInvariant());
            SetField(ref _selectedRoleTag, $"[{profile.RoleShortTag}]");
            SetField(ref _selectedWeaponTag, profile.WeaponShortTag);
            SetField(ref _selectedSigTag, profile.SignatureTag);
            SetField(ref _selectedQuip, $"\"{profile.Quip}\"");
            SetField(ref _aimStat, profile.Stats.Aim);
            SetField(ref _aggroStat, profile.Stats.Aggro);
            SetField(ref _coolStat, profile.Stats.Cool);
            SetField(ref _greedStat, profile.Stats.Greed);
            SetField(ref _craftStat, profile.Stats.Craft);
        }
        else
        {
            SetField(ref _hasSelectedDossier, false);
            SetField(ref _selectedCallsign, string.Empty);
            SetField(ref _selectedRoleTag, string.Empty);
            SetField(ref _selectedWeaponTag, string.Empty);
            SetField(ref _selectedSigTag, string.Empty);
            SetField(ref _selectedQuip, string.Empty);
            SetField(ref _aimStat, 0);
            SetField(ref _aggroStat, 0);
            SetField(ref _coolStat, 0);
            SetField(ref _greedStat, 0);
            SetField(ref _craftStat, 0);
        }
    }

    private void SelectSlotByKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
        {
            return;
        }
        if (idx < 0 || idx >= MatchState.ContenderCount || !_lastSlots[idx].HasBotDossier)
        {
            return;
        }
        if (_selectedSlotIndex != idx)
        {
            int prev = _selectedSlotIndex;
            _selectedSlotIndex = idx;
            if (prev >= 0 && prev < MatchState.ContenderCount)
            {
                var pSnap = _lastSlots[prev];
                if (pSnap.IsSelected)
                {
                    UpdateSlot(prev, new SlotSnapshot(
                        pSnap.Key, pSnap.SlotLabel, pSnap.SquadBadge, pSnap.SquadColorIdx,
                        pSnap.Name, pSnap.NameStyle, pSnap.RoleBadge, pSnap.RoleStyle,
                        pSnap.ReadyBadge, pSnap.ReadyStyle, pSnap.FrameKind,
                        pSnap.RoleShortTag, pSnap.HasBotDossier, isSelected: false));
                }
            }
            var nSnap = _lastSlots[idx];
            UpdateSlot(idx, new SlotSnapshot(
                nSnap.Key, nSnap.SlotLabel, nSnap.SquadBadge, nSnap.SquadColorIdx,
                nSnap.Name, nSnap.NameStyle, nSnap.RoleBadge, nSnap.RoleStyle,
                nSnap.ReadyBadge, nSnap.ReadyStyle, nSnap.FrameKind,
                nSnap.RoleShortTag, nSnap.HasBotDossier, isSelected: true));
            RefreshSelectedDossier();
            PushLobbyState();
        }
    }

    private void PushLobbyState(bool force = false)
    {
        if (_thingUi is null || (!force && !_stateDirty))
        {
            return;
        }
        _stateDirty = false;

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, LobbyStateSchema, LobbyStateKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(LobbyStateMembers.Length);
            WS(ref w, _modeBadge);
            WB(ref w, _modeColor == 0);
            WB(ref w, _modeColor == 1);
            WB(ref w, _modeColor == 2);
            WS(ref w, _countdownText);
            WB(ref w, _countdownColor == 0);
            WB(ref w, _countdownColor == 1);
            WB(ref w, _countdownColor == 2);
            WB(ref w, _countdownColor == 3);
            WS(ref w, _rosterSummary);
            WS(ref w, _mapVal);
            WS(ref w, _mapLabel);
            WS(ref w, _seedText);
            WS(ref w, _squadVal);
            WS(ref w, _squadLabel);
            WS(ref w, _weatherVal);
            WS(ref w, _weatherLabel);
            WS(ref w, _weatherSummary);
            WS(ref w, _authorityNote);
            WB(ref w, _isHost);
            WB(ref w, !_isHost);
            WS(ref w, _switchSquadText);
            WB(ref w, _canSwitchSquad);
            WS(ref w, _readyText);
            WB(ref w, _canReady);
            WB(ref w, _localReady);
            WB(ref w, !_localReady);
            WS(ref w, _launchText);
            WB(ref w, _showLaunch);
            WS(ref w, _netStatus);
            WS(ref w, _selectedCallsign);
            WS(ref w, _selectedRoleTag);
            WS(ref w, _selectedWeaponTag);
            WS(ref w, _selectedSigTag);
            WS(ref w, _selectedQuip);
            WB(ref w, _hasSelectedDossier);
            WS(ref w, _aimStat.ToString(CultureInfo.InvariantCulture));
            WS(ref w, _aggroStat.ToString(CultureInfo.InvariantCulture));
            WS(ref w, _coolStat.ToString(CultureInfo.InvariantCulture));
            WS(ref w, _greedStat.ToString(CultureInfo.InvariantCulture));
            WS(ref w, _craftStat.ToString(CultureInfo.InvariantCulture));
            WritePipBools(ref w, _aimStat, ref written);
            WritePipBools(ref w, _aggroStat, ref written);
            WritePipBools(ref w, _coolStat, ref written);
            WritePipBools(ref w, _greedStat, ref written);
            WritePipBools(ref w, _craftStat, ref written);
            if (written != LobbyStateMembers.Length)
            {
                throw new InvalidOperationException($"LobbyState mismatch: wrote {written}, schema {LobbyStateMembers.Length}.");
            }
        });
    }

    private static void WritePipBools(ref MessagePackWriter wr, int statValue, ref int written)
    {
        int litCount = statValue <= 0 ? 0 : Math.Clamp((statValue * 8 + 50) / 100, 1, 8);
        for (int i = 0; i < 8; i++)
        {
            wr.Write(i < litCount);
            written++;
        }
    }

    private void OnLobbyTextBlurred(string nodeId, string text)
    {
        if (!string.Equals(nodeId, "lobby_seed", StringComparison.Ordinal))
        {
            return;
        }
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby ||
            !lobby.HostSlotId.HasValue || lobby.HostSlotId.Value != _activeSession.LocalContenderId)
        {
            return;
        }

        string raw = text ?? string.Empty;
        string trimmed = raw.Trim();
        if (trimmed.Length > 12) trimmed = trimmed[..12];
        bool stateChanged = !string.Equals(_seedText, trimmed, StringComparison.Ordinal);
        bool draftDiverged = !string.Equals(raw, trimmed, StringComparison.Ordinal);
        if (stateChanged)
        {
            _seedText = trimmed;
            _stateDirty = true;
            PushLobbyState();
        }
        if (draftDiverged)
        {
            _thingUi?.ResetActiveSurfaceDrafts();
        }
    }

    private CommandResult HandleLobbyCommand(CommandInvocation inv)
    {
        if (TryGetCapturedText(inv, "lobby_seed", out string? rawSeed))
        {
            string trimmed = (rawSeed ?? string.Empty).Trim();
            if (trimmed.Length > 12) trimmed = trimmed[..12];
            _seedText = trimmed;
        }

        switch (inv.Command)
        {
            case "lobby_select_map":
                if (TryGetCapturedChoice(inv, "lobby_map", out string? mapChoice))
                {
                    _mapVal = string.Equals(mapChoice, "desert", StringComparison.OrdinalIgnoreCase) ? "desert" : "sion";
                    _mapLabel = _mapVal == "desert" ? "DESERT RING" : "SION (3KM ALPINE)";
                }
                ApplyConfigFromUi();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_select_squad":
                if (TryGetCapturedChoice(inv, "lobby_squad", out string? sqChoice) &&
                    byte.TryParse(sqChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq))
                {
                    byte clamped = (byte)Math.Clamp((int)sq, 1, 4);
                    _squadVal = clamped.ToString(CultureInfo.InvariantCulture);
                    _squadLabel = clamped switch { 1 => "FFA (1)", 2 => "DUO (2)", 3 => "TRIO (3)", _ => "QUAD (4)" };
                }
                ApplyConfigFromUi();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_submit_seed":
            case "lobby_apply":
                ApplyConfigFromUi();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_random_seed":
                if (IsLocalHost())
                {
                    int nextSeed = MatchRules.RollFreshRandomSeed();
                    _seedText = nextSeed.ToString(CultureInfo.InvariantCulture);
                    _stateDirty = true;
                    PushLobbyState();
                    ApplyConfigFromUi();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_select_weather":
                if (TryGetCapturedChoice(inv, "lobby_weather", out string? wChoice) &&
                    int.TryParse(wChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wIdx))
                {
                    ApplyWeatherFromUi(wIdx);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_switch_squad":
                OnSwitchSquadPressed();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "lobby_ready":
                OnReadyPressed();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "lobby_launch":
                OnLaunchPressed();
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "lobby_leave":
                LeaveRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "lobby_select_slot":
                if (inv.Items.Length > 0)
                {
                    SelectSlotByKey(inv.Items[0]);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            default:
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
        }
    }

    private bool IsLocalHost() =>
        _activeSession?.LobbyState is { } lobby &&
        lobby.HostSlotId.HasValue &&
        lobby.HostSlotId.Value == _activeSession.LocalContenderId;

    private void OnReadyPressed()
    {
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby) return;
        int localId = _activeSession.LocalContenderId;
        bool currentReady = false;
        for (int i = 0; i < lobby.Slots.Count; i++)
        {
            if (lobby.Slots[i].SlotId == localId)
            {
                currentReady = lobby.Slots[i].IsReady;
                break;
            }
        }
        _activeSession.SetLobbyReady(!currentReady);
    }

    private void OnSwitchSquadPressed()
    {
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby) return;
        byte squadSize = (byte)Math.Clamp((int)lobby.SquadSize, 1, 4);
        if (squadSize <= 1) return;

        int maxSquads = Math.Max(1, (MatchState.ContenderCount + squadSize - 1) / squadSize);
        int localId = _activeSession.LocalContenderId;
        byte curSq = 0;
        for (int i = 0; i < lobby.Slots.Count; i++)
        {
            if (lobby.Slots[i].SlotId == localId)
            {
                curSq = lobby.Slots[i].SquadId;
                break;
            }
        }
        byte nextSq = (byte)((curSq + 1) % maxSquads);
        _activeSession.RequestLobbySquad(nextSq);
    }

    private void OnLaunchPressed()
    {
        _activeSession?.RequestLobbyStart();
    }

    private void ApplyConfigFromUi()
    {
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby) return;
        if (!lobby.HostSlotId.HasValue || lobby.HostSlotId.Value != _activeSession.LocalContenderId) return;

        var mapKind = string.Equals(_mapVal, "desert", StringComparison.OrdinalIgnoreCase)
            ? ArenaMapKind.Desert
            : ArenaMapKind.Sion;
        int seed = int.TryParse(_seedText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : lobby.SelectedSeed;
        byte squadSize = byte.TryParse(_squadVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sq)
            ? (byte)Math.Clamp((int)sq, 1, 4)
            : (byte)Math.Clamp((int)lobby.SquadSize, 1, 4);

        _seedText = seed.ToString(CultureInfo.InvariantCulture);
        _stateDirty = true;
        PushLobbyState();
        _activeSession.RequestLobbyConfig(seed, mapKind, squadSize);
    }

    private void ApplyWeatherFromUi(int optionIdx)
    {
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby) return;
        if (!lobby.HostSlotId.HasValue || lobby.HostSlotId.Value != _activeSession.LocalContenderId) return;
        WeatherMode mode = OptionIndexToWeatherMode(optionIdx);
        _lastSyncedWeather = (byte)mode;
        int clampedIdx = WeatherModeToOptionIndex(mode);
        _weatherVal = clampedIdx.ToString(CultureInfo.InvariantCulture);
        _weatherLabel = WeatherOptions[clampedIdx].Label;
        _stateDirty = true;
        PushLobbyState();
        _activeSession.RequestSetWeatherMode(mode);
    }

    private static int WeatherModeToOptionIndex(WeatherMode mode) => mode switch
    {
        WeatherMode.LiveSion => 0,
        WeatherMode.Clear => 1,
        WeatherMode.StormBreak => 2,
        WeatherMode.OvercastFog => 3,
        WeatherMode.RainStorm => 4,
        WeatherMode.SnowSquall => 5,
        WeatherMode.NightClear => 6,
        WeatherMode.GoldenHour => 7,
        _ => 1
    };

    private static WeatherMode OptionIndexToWeatherMode(int idx) => idx switch
    {
        0 => WeatherMode.LiveSion,
        1 => WeatherMode.Clear,
        2 => WeatherMode.StormBreak,
        3 => WeatherMode.OvercastFog,
        4 => WeatherMode.RainStorm,
        5 => WeatherMode.SnowSquall,
        6 => WeatherMode.NightClear,
        7 => WeatherMode.GoldenHour,
        _ => WeatherMode.Clear
    };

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

    public static SurfaceDocument BuildLobbySurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, LobbyStateSchema, LobbyStateKey);

        var headerRow = Row("lobby_hdr_row", new ThingNode[]
        {
            Label("lobby_title", "PRE-MATCH ORBITAL LOBBY", "heading_lg"),
            BoundLabel("lobby_mode_cyan", st, "mode_badge", "badge_cyan", visible: StateBindBool(st, "mode_cyan")),
            BoundLabel("lobby_mode_orange", st, "mode_badge", "badge_orange", visible: StateBindBool(st, "mode_orange")),
            BoundLabel("lobby_mode_red", st, "mode_badge", "badge_red", visible: StateBindBool(st, "mode_red"))
        }, gap: 12.0, justifyContent: new ContentAlignSpaceBetween());

        var countdownBanner = Col(
            "lobby_cd_banner",
            new ThingNode[]
            {
                CenteredLabel("lobby_cd_cyan", StateBindText(st, "countdown_text"), "heading_cyan"),
            },
            padding: Pad(12.0, 8.0),
            paint: new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.GoldCol, 1.0), 0.0));
        // Swap banner content cleanly per countdown color state
        var countdownBannerFull = Col(
            "lobby_cd_wrap",
            new ThingNode[]
            {
                new BoxNode(
                    Common("lobby_cd_box"),
                    MakeStyle(direction: new DirectionColumn(), padding: Pad(12.0, 8.0), alignItems: new ItemAlignCenter(), justifyContent: new ContentAlignCenter()),
                    new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.GoldCol, 1.0), 0.0),
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("lobby_cd_lbl_c", st, "countdown_text", "heading_cyan", visible: StateBindBool(st, "cd_cyan")),
                        BoundLabel("lobby_cd_lbl_g", st, "countdown_text", "heading_gold", visible: StateBindBool(st, "cd_gold")),
                        BoundLabel("lobby_cd_lbl_o", st, "countdown_text", "heading_orange", visible: StateBindBool(st, "cd_orange")),
                        BoundLabel("lobby_cd_lbl_r", st, "countdown_text", "body_red", visible: StateBindBool(st, "cd_red"))
                    })
            });
        _ = countdownBanner;

        var slotInner = new BoxNode(
            Common("lobby_slot_frame"),
            MakeStyle(
                direction: new DirectionRow(),
                gapX: 8.0,
                padding: Pad(8.0, 3.0),
                minHeight: Px(25.0),
                alignItems: new ItemAlignCenter(),
                grow: 1.0),
            new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 140), 1.0), 0.0),
            new RoleListItem(),
            new ThingNode[]
            {
                // Highlight border/fill for local human slot
                new BoxNode(
                    Common("lobby_slot_local_bg", StateBindBool(ItemState, "is_local")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgHover, new Border(ImperialThingPalette.CyanCol, 1.0), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),
                new BoxNode(
                    Common("lobby_slot_human_bg", StateBindBool(ItemState, "is_other_human")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.BorderCol, 1.0), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),
                new BoxNode(
                    Common("lobby_slot_sel_bg", StateBindBool(ItemState, "is_selected")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgPressed, new Border(ImperialThingPalette.GoldCol, 1.5), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),

                FixedBoundLabel("ls_idx", ItemState, "slot_label", 60.0, "caption"),

                new BoxNode(
                    Common("ls_sq_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(54.0), minWidth: Px(54.0), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_sq_0", ItemState, "squad_badge", "caption_olive", visible: StateBindBool(ItemState, "sq_0")),
                        BoundLabel("ls_sq_1", ItemState, "squad_badge", "caption_cyan", visible: StateBindBool(ItemState, "sq_1")),
                        BoundLabel("ls_sq_2", ItemState, "squad_badge", "caption_gold", visible: StateBindBool(ItemState, "sq_2")),
                        BoundLabel("ls_sq_3", ItemState, "squad_badge", "caption_orange", visible: StateBindBool(ItemState, "sq_3")),
                        BoundLabel("ls_sq_4", ItemState, "squad_badge", "caption_olive", visible: StateBindBool(ItemState, "sq_4")),
                        BoundLabel("ls_sq_5", ItemState, "squad_badge", "caption_cyan", visible: StateBindBool(ItemState, "sq_5")),
                        BoundLabel("ls_sq_m", ItemState, "squad_badge", "caption", visible: StateBindBool(ItemState, "sq_muted"))
                    }),

                new BoxNode(
                    Common("ls_name_box"),
                    MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_name_l", ItemState, "name", "body_sm", visible: StateBindBool(ItemState, "name_light")),
                        BoundLabel("ls_name_w", ItemState, "name", "body_white", visible: StateBindBool(ItemState, "name_white")),
                        BoundLabel("ls_name_m", ItemState, "name", "body_muted", visible: StateBindBool(ItemState, "name_muted"))
                    }),

                new BoxNode(
                    Common("ls_role_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(104.0), minWidth: Px(104.0), justifyContent: new ContentAlignEnd(), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_role_g", ItemState, "role_badge", "caption_gold", visible: StateBindBool(ItemState, "role_gold")),
                        BoundLabel("ls_role_c", ItemState, "role_badge", "caption_cyan", visible: StateBindBool(ItemState, "role_cyan")),
                        BoundLabel("ls_role_m", ItemState, "role_badge", "caption", visible: StateBindBool(ItemState, "role_muted"))
                    }),

                new BoxNode(
                    Common("ls_rdy_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(72.0), minWidth: Px(72.0), justifyContent: new ContentAlignEnd(), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("ls_rdy_ol", ItemState, "ready_badge", "caption_olive", visible: StateBindBool(ItemState, "ready_olive")),
                        BoundLabel("ls_rdy_or", ItemState, "ready_badge", "caption_orange", visible: StateBindBool(ItemState, "ready_orange")),
                        BoundLabel("ls_rdy_m", ItemState, "ready_badge", "caption", visible: StateBindBool(ItemState, "ready_muted"))
                    })
            });

        var slotTemplate = new ButtonNode(
            Common("lobby_slot_btn"),
            new ThingNode[] { slotInner },
            CmdRef("lobby_select_slot"),
            AlwaysEnabled);

        static ThingNode BuildStatPipRow(StateRef stRef, string idPrefix, string label, string memberPrefix, string valMember, Rgba fillCol)
        {
            var pips = new ThingNode[8];
            for (int p = 0; p < 8; p++)
            {
                pips[p] = new BoxNode(
                    Common($"{idPrefix}_pip_bg_{p}"),
                    MakeStyle(width: Px(13.0), height: Px(7.0)),
                    new Paint(ImperialThingPalette.BgDark, new Border(ImperialThingPalette.BorderCol, 1.0), 0.0),
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        new BoxNode(
                            Common($"{idPrefix}_pip_on_{p}", StateBindBool(stRef, $"{memberPrefix}_{p}")),
                            MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                            new Paint(fillCol, null, 0.0),
                            new RoleGroup(),
                            Array.Empty<ThingNode>())
                    });
            }

            return Row($"{idPrefix}_row", new ThingNode[]
            {
                FixedLabel($"{idPrefix}_lbl", label, 34.0, "caption_gold"),
                new BoxNode(
                    Common($"{idPrefix}_bar"),
                    MakeStyle(direction: new DirectionRow(), gapX: 2.0, alignItems: new ItemAlignCenter()),
                    EmptyPaint,
                    new RoleGroup(),
                    pips),
                FixedBoundLabel($"{idPrefix}_val", stRef, valMember, 22.0, "caption_light")
            }, gap: 6.0);
        }

        var dossierPanel = new BoxNode(
            Common("lobby_dossier_card", StateBindBool(st, "has_dossier")),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 4.0,
                padding: Pad(10.0, 7.0),
                alignItems: new ItemAlignStretch()),
            new Paint(ImperialThingPalette.BgInner, new Border(ImperialThingPalette.WithAlpha(ImperialThingPalette.GoldCol, 180), 1.0), 0.0),
            new RoleGroup(),
            new ThingNode[]
            {
                Row("lobby_dos_hdr", new ThingNode[]
                {
                    Label("lobby_dos_kicker", "CONTENDER DOSSIER", "caption_orange"),
                    BoundLabel("lobby_dos_name", st, "selected_callsign", "heading_gold"),
                    BoundLabel("lobby_dos_role", st, "selected_role_tag", "caption_cyan"),
                    BoundLabel("lobby_dos_wpn", st, "selected_weapon_tag", "caption_olive"),
                    BoundLabel("lobby_dos_sig", st, "selected_sig_tag", "caption")
                }, gap: 8.0),
                BoundLabel("lobby_dos_quip", st, "selected_quip", "caption_light"),
                Row("lobby_dos_stats_grid", new ThingNode[]
                {
                    Col("lobby_dos_col_l", new ThingNode[]
                    {
                        BuildStatPipRow(st, "dos_aim", "AIM", "aim", "aim_val", ImperialThingPalette.CyanCol),
                        BuildStatPipRow(st, "dos_agg", "AGG", "agg", "agg_val", ImperialThingPalette.OrangeCol),
                        BuildStatPipRow(st, "dos_col", "COL", "col", "col_val", ImperialThingPalette.OliveCol)
                    }, gap: 3.0, grow: 1.0),
                    Col("lobby_dos_col_r", new ThingNode[]
                    {
                        BuildStatPipRow(st, "dos_grd", "GRD", "grd", "grd_val", ImperialThingPalette.GoldCol),
                        BuildStatPipRow(st, "dos_crf", "CRF", "crf", "crf_val", ImperialThingPalette.TextLight)
                    }, gap: 3.0, grow: 1.0)
                }, gap: 14.0, alignItems: new ItemAlignStart())
            });

        var leftCol = new BoxNode(
            Common("lobby_left_col"),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 3.0,
                grow: 1.35,
                shrink: 1.0,
                basis: Px(0.0),
                alignItems: new ItemAlignStretch()),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[]
            {
                Label("lobby_roster_hdr", "CONTENDER ROSTER (SLOTS 01 – 12)  •  CLICK BOT TO INSPECT", "caption_orange"),
                Repeat(
                    "lobby_slots_repeat",
                    new RecordsSource(ThingUiLayer.DefaultProviderId, LobbySlotSchema, LobbySlotKeyPrefix),
                    "key",
                    slotTemplate),
                BoundLabel("lobby_roster_summary", st, "roster_summary", "caption_olive"),
                dossierPanel
            });

        var rightCol = new BoxNode(
            Common("lobby_right_col"),
            MakeStyle(
                direction: new DirectionColumn(),
                gapY: 8.0,
                grow: 1.0,
                shrink: 1.0,
                basis: Px(0.0),
                alignItems: new ItemAlignStretch()),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[]
            {
                Label("lobby_cfg_hdr", "DROP ZONE CONFIGURATION", "caption_gold"),
                Divider("lobby_cfg_div1"),

                Row("lobby_map_row", new ThingNode[]
                {
                    FixedLabel("lobby_map_lbl", "MAP", 68.0, "body_muted"),
                    SelectField("lobby_map", MapOptions, st, "map_val", "lobby_select_map"),
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_map_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_map_ro_lbl", "MAP", 68.0, "body_muted"),
                    BoundLabel("lobby_map_ro_val", st, "map_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_seed_row", new ThingNode[]
                {
                    FixedLabel("lobby_seed_lbl", "SEED", 68.0, "body_muted"),
                    TextInputField("lobby_seed", "42", StateBindText(st, "seed_text"), "lobby_submit_seed"),
                    ImperialButton("lobby_btn_rnd", "RND", "lobby_random_seed", ImperialThingPalette.BorderCol, minHeight: 26.0, textStyle: "button_sm", width: 54.0)
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_seed_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_seed_ro_lbl", "SEED", 68.0, "body_muted"),
                    BoundLabel("lobby_seed_ro_val", st, "seed_text", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_squad_row", new ThingNode[]
                {
                    FixedLabel("lobby_squad_lbl", "SQUAD", 68.0, "body_muted"),
                    SelectField("lobby_squad", SquadOptions, st, "squad_val", "lobby_select_squad")
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_squad_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_squad_ro_lbl", "SQUAD", 68.0, "body_muted"),
                    BoundLabel("lobby_squad_ro_val", st, "squad_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                Row("lobby_weather_row", new ThingNode[]
                {
                    FixedLabel("lobby_weather_lbl", "WEATHER", 68.0, "body_muted"),
                    SelectField("lobby_weather", WeatherOptions, st, "weather_val", "lobby_select_weather")
                }, gap: 8.0, visible: StateBindBool(st, "is_host")),

                Row("lobby_weather_ro_row", new ThingNode[]
                {
                    FixedLabel("lobby_weather_ro_lbl", "WEATHER", 68.0, "body_muted"),
                    BoundLabel("lobby_weather_ro_val", st, "weather_label", "body")
                }, gap: 8.0, visible: StateBindBool(st, "is_not_host")),

                BoundLabel("lobby_weather_telem", st, "weather_summary", "caption_cyan_sm", wrap: true),

                ImperialButton("lobby_btn_apply", "APPLY MAP, SEED & SQUAD", "lobby_apply", ImperialThingPalette.GoldCol, minHeight: 32.0, textStyle: "button_sm", enabled: StateBindBool(st, "is_host"), visible: StateBindBool(st, "is_host")),

                BoundLabel("lobby_auth_host", st, "authority_note", "caption_gold", wrap: true, visible: StateBindBool(st, "is_host")),
                BoundLabel("lobby_auth_client", st, "authority_note", "caption", wrap: true, visible: StateBindBool(st, "is_not_host")),

                Divider("lobby_cfg_div2"),
                new BoxNode(Common("lobby_spacer"), MakeStyle(grow: 1.0), EmptyPaint, new RoleGroup(), Array.Empty<ThingNode>()),

                ImperialBoundButton("lobby_btn_switch_sq", st, "switch_squad_text", "lobby_switch_squad", SquadPalette[0], minHeight: 36.0, textStyle: "button_sm", enabled: StateBindBool(st, "can_switch_squad")),
                ImperialBoundButton("lobby_btn_ready_on", st, "ready_text", "lobby_ready", ImperialThingPalette.OliveCol, minHeight: 40.0, textStyle: "button", enabled: StateBindBool(st, "can_ready"), visible: StateBindBool(st, "ready_on")),
                ImperialBoundButton("lobby_btn_ready_off", st, "ready_text", "lobby_ready", ImperialThingPalette.CyanCol, minHeight: 40.0, textStyle: "button", enabled: StateBindBool(st, "can_ready"), visible: StateBindBool(st, "ready_off")),
                ImperialBoundButton("lobby_btn_launch", st, "launch_text", "lobby_launch", ImperialThingPalette.OliveCol, minHeight: 40.0, textStyle: "button", enabled: StateBindBool(st, "is_host"), visible: StateBindBool(st, "show_launch")),
                ImperialButton("lobby_btn_leave", "LEAVE TO MENU", "lobby_leave", ImperialThingPalette.RedCol, minHeight: 36.0, textStyle: "button_sm")
            });

        var bodyRow = Row("lobby_body_row", new ThingNode[] { leftCol, rightCol }, gap: 16.0, alignItems: new ItemAlignStretch(), grow: 1.0);

        var panel = ImperialPanel(
            "lobby_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                headerRow,
                countdownBannerFull,
                bodyRow,
                BoundLabel("lobby_net_status", st, "net_status", "caption", wrap: true)
            },
            gap: 10.0,
            padH: 18.0,
            padV: 16.0,
            bgAlpha: 235,
            borderWidth: 2.0,
            cornerLen: 18.0,
            width: Px(1030.0),
            height: Px(660.0));

        var scrim = Col(
            "lobby_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(new Rgba(8, 10, 8, 92), null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "lobby",
            version: 1,
            title: "Pre-Match Orbital Lobby",
            root: scrim,
            commands: new[]
            {
                Cmd("lobby_select_map", "lobby_map"),
                Cmd("lobby_select_squad", "lobby_squad"),
                Cmd("lobby_submit_seed", "lobby_seed"),
                Cmd("lobby_apply", "lobby_map", "lobby_seed", "lobby_squad"),
                Cmd("lobby_random_seed"),
                Cmd("lobby_select_weather", "lobby_weather"),
                Cmd("lobby_switch_squad"),
                Cmd("lobby_ready"),
                Cmd("lobby_launch"),
                Cmd("lobby_leave"),
                Cmd("lobby_select_slot")
            });
    }
}
