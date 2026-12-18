using System;
using System.Globalization;
using GameCult.Thing.Contract;
using Godot;
using MessagePack;
using RustToDust.Core;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Authoritative pre-match orbital lobby and solo briefing overlay (<see cref="MatchPhase.Lobby"/>)
/// rendered via Thing 2 (<c>thing-ffi</c>) on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class LobbyScreen : Godot.Node
{
    public static string LobbySurfaceKey => LobbySurfaceBuilder.LobbySurfaceKey;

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
    private byte? _lastSyncedTimeOfDay;

    private string _panelTitle = "PRE-MATCH ORBITAL LOBBY";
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
    private string _todVal = "0";
    private string _todLabel = "LIVE (SION CLOCK)";
    private string _weatherSummary = "SION (SIO): --\u00b0C \u2022 --% CLOUD \u2022 -- m/s \u2022 Data: Open-Meteo / MeteoSwiss";
    private string _authorityNote = "HOST AUTHORITY: You control drop zone, seed, squad mode, and forced launch.";
    private bool _isHost;
    private string _switchSquadText = "SWITCH SQUAD  [SQ 1]";
    private bool _canSwitchSquad = true;
    private string _readyText = "READY UP";
    private bool _showReady = true;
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

        _thingUi.RegisterSchema(LobbySurfaceBuilder.LobbyStateSchema, LobbySurfaceBuilder.LobbyStateMembers);
        _thingUi.RegisterSchema(LobbySurfaceBuilder.LobbySlotSchema, LobbySurfaceBuilder.LobbySlotMembers);

        _thingUi.RegisterSurface(LobbySurfaceBuilder.BuildLobbySurface(), HandleLobbyCommand, OnLobbyTextBlurred);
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
            _lastSyncedTimeOfDay = null;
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
        bool isSolo = net.Mode == NetworkMode.Solo;

        SetField(ref _panelTitle, isSolo ? "SOLO DEPLOYMENT BRIEFING" : "PRE-MATCH ORBITAL LOBBY");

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
            SetField(ref _showReady, false);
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
                int sqColIdx = squadSize > 1 ? (slot.SquadId % LobbySurfaceBuilder.SquadPalette.Length) : -1;

                if (slot.IsHuman)
                {
                    humanCount++;
                    if (slot.IsReady) readyCount++;
                    if (isLocalSlot) localReady = slot.IsReady;

                    string name = string.IsNullOrWhiteSpace(slot.Callsign) ? $"Pilot {slot.SlotId + 1}" : slot.Callsign;
                    string role = isSolo
                        ? "[SOLO / YOU]"
                        : (isHostSlot ? (isLocalSlot ? "[HOST / YOU]" : "[HOST]") : (isLocalSlot ? "[YOU]" : "[PILOT]"));
                    string ready = isSolo ? "[DROP]" : (slot.IsReady ? "[READY]" : "[WAIT]");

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
                        readyStyle: (isSolo || slot.IsReady) ? 0 : 1,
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

        SetField(ref _rosterSummary, isSolo
            ? $"PILOT: {humanCount}/1   •   AI CONTENDERS: {aiCount}   •   SQUAD: {(squadSize > 1 ? $"{squadSize}-PILOT" : "FFA")}"
            : $"HUMANS: {humanCount}/{MatchState.ContenderCount}   •   READY: {readyCount}/{Math.Max(1, humanCount)}   •   AI BACKFILL: {aiCount}");

        if (isSolo)
        {
            SetField(ref _countdownText, "SOLO BRIEFING  •  CONFIGURE DROP ZONE & PRESS LAUNCH DROP");
            SetField(ref _countdownColor, 0);
        }
        else if (lobby.CountdownSeconds is float cd)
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

        (WeatherMode normWeather, TimeOfDayMode normTod) = WeatherPresets.NormalizeEnvironment(
            (WeatherMode)lobby.SelectedWeatherMode,
            (TimeOfDayMode)lobby.SelectedTimeOfDayMode);
        if (_lastSyncedWeather != (byte)normWeather)
        {
            _lastSyncedWeather = (byte)normWeather;
            int idx = LobbySurfaceBuilder.WeatherModeToOptionIndex(normWeather);
            SetField(ref _weatherVal, idx.ToString(CultureInfo.InvariantCulture));
            SetField(ref _weatherLabel, LobbySurfaceBuilder.WeatherOptions[idx].Label);
        }
        if (_lastSyncedTimeOfDay != (byte)normTod)
        {
            _lastSyncedTimeOfDay = (byte)normTod;
            int todIdx = LobbySurfaceBuilder.TimeOfDayToOptionIndex(normTod);
            SetField(ref _todVal, todIdx.ToString(CultureInfo.InvariantCulture));
            SetField(ref _todLabel, LobbySurfaceBuilder.TimeOfDayOptions[todIdx].Label);
        }

        SetField(ref _isHost, isHost);
        SetField(ref _authorityNote, isSolo
            ? "SOLO DEPLOYMENT: Configure map, seed, squad mode, Sion weather, and time of day."
            : (isHost
                ? "HOST AUTHORITY: You control drop zone, seed, squad mode, weather, time of day, and forced launch."
                : "READ-ONLY: Only the match host can edit map, seed, squad mode, weather, or force launch."));

        SetField(ref _canSwitchSquad, squadSize > 1);
        SetField(ref _switchSquadText, squadSize > 1
            ? $"SWITCH SQUAD  [SQ {localSquadId + 1}]"
            : "SWITCH SQUAD (FFA)");

        SetField(ref _showReady, !isSolo);
        SetField(ref _canReady, !isSolo);
        SetField(ref _localReady, !isSolo && localReady);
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

        string recKey = $"{LobbySurfaceBuilder.LobbySlotKeyPrefix}{snap.Key}";
        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, LobbySurfaceBuilder.LobbySlotSchema, recKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(LobbySurfaceBuilder.LobbySlotMembers.Length);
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
            if (written != LobbySurfaceBuilder.LobbySlotMembers.Length)
            {
                throw new InvalidOperationException($"LobbySlot state mismatch: wrote {written}, schema {LobbySurfaceBuilder.LobbySlotMembers.Length}.");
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

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, LobbySurfaceBuilder.LobbyStateSchema, LobbySurfaceBuilder.LobbyStateKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(LobbySurfaceBuilder.LobbyStateMembers.Length);
            WS(ref w, _panelTitle);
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
            WS(ref w, _todVal);
            WS(ref w, _todLabel);
            WS(ref w, _weatherSummary);
            WS(ref w, _authorityNote);
            WB(ref w, _isHost);
            WB(ref w, !_isHost);
            WS(ref w, _switchSquadText);
            WB(ref w, _canSwitchSquad);
            WS(ref w, _readyText);
            WB(ref w, _showReady);
            WB(ref w, _canReady);
            WB(ref w, _showReady && _localReady);
            WB(ref w, _showReady && !_localReady);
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
            if (written != LobbySurfaceBuilder.LobbyStateMembers.Length)
            {
                throw new InvalidOperationException($"LobbyState mismatch: wrote {written}, schema {LobbySurfaceBuilder.LobbyStateMembers.Length}.");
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

            case "lobby_select_tod":
                if (TryGetCapturedChoice(inv, "lobby_tod", out string? todChoice) &&
                    int.TryParse(todChoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out int todIdx))
                {
                    ApplyTimeOfDayFromUi(todIdx);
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
        if (_activeSession.ConnectionStatus.Mode == NetworkMode.Solo) return;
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
        WeatherMode mode = LobbySurfaceBuilder.OptionIndexToWeatherMode(optionIdx);
        TimeOfDayMode curTod = Enum.IsDefined((TimeOfDayMode)lobby.SelectedTimeOfDayMode)
            ? (TimeOfDayMode)lobby.SelectedTimeOfDayMode
            : TimeOfDayMode.Day;
        _lastSyncedWeather = (byte)mode;
        int clampedIdx = LobbySurfaceBuilder.WeatherModeToOptionIndex(mode);
        _weatherVal = clampedIdx.ToString(CultureInfo.InvariantCulture);
        _weatherLabel = LobbySurfaceBuilder.WeatherOptions[clampedIdx].Label;
        _stateDirty = true;
        PushLobbyState();
        _activeSession.RequestSetEnvironment(mode, curTod);
    }

    private void ApplyTimeOfDayFromUi(int optionIdx)
    {
        if (_activeSession is null || _activeSession.LobbyState is not { } lobby) return;
        if (!lobby.HostSlotId.HasValue || lobby.HostSlotId.Value != _activeSession.LocalContenderId) return;
        TimeOfDayMode tod = LobbySurfaceBuilder.OptionIndexToTimeOfDay(optionIdx);
        WeatherMode curWeather = Enum.IsDefined((WeatherMode)lobby.SelectedWeatherMode)
            ? (WeatherMode)lobby.SelectedWeatherMode
            : WeatherMode.Clear;
        (WeatherMode normWeather, TimeOfDayMode normTod) = WeatherPresets.NormalizeEnvironment(curWeather, tod);
        _lastSyncedTimeOfDay = (byte)normTod;
        int clampedIdx = LobbySurfaceBuilder.TimeOfDayToOptionIndex(normTod);
        _todVal = clampedIdx.ToString(CultureInfo.InvariantCulture);
        _todLabel = LobbySurfaceBuilder.TimeOfDayOptions[clampedIdx].Label;
        _stateDirty = true;
        PushLobbyState();
        _activeSession.RequestSetEnvironment(normWeather, normTod);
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
}
