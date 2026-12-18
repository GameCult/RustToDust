using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using GameCult.Thing.Contract;
using Godot;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;
using ThingNode = GameCult.Thing.Contract.Node;
using static RustToDust.ThingBridge.ThingUiBuilder;

namespace RustToDust.Client;

/// <summary>
/// Public Yggdrasil directory server browser with live non-blocking UDP <c>RTDP</c>
/// ping probes, optional <c>127.0.0.1:3076</c> localhost probe, and direct <c>IP:Port</c> join —
/// rendered via Thing 2 (<c>thing-ffi</c>) on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class ServerBrowser : Godot.Node
{
    public const string DefaultDirectoryUrl = "https://eureka.gamecult.org/rtd-directory";
    public static readonly string ServerBrowserSurfaceKey = ThingKeys.SurfaceKey(ThingUiLayer.DefaultProviderId, "server_browser");

    private const string BrowserStateSchema = "rtd.browser.state.v1";
    private const string BrowserStateKey = "rtd:state:browser";
    private const string BrowserRowSchema = "rtd.browser_row.state.v1";
    private const string BrowserRowKeyPrefix = "rtd:state:browser_row:";

    private static readonly string[] BrowserStateMembers =
    {
        "dir_status",
        "dir_status_warn",
        "dir_status_ok",
        "callsign",
        "probe_localhost",
        "direct_endpoint",
        "footer_error",
        "show_footer_error",
        "can_replace_key"
    };

    private static readonly string[] BrowserRowMembers =
    {
        "key",
        "name",
        "map",
        "players",
        "phase",
        "ping",
        "endpoint",
        "is_selected",
        "is_unselected",
        "name_light",
        "name_muted",
        "phase_olive",
        "phase_gold",
        "phase_cyan",
        "phase_red",
        "phase_muted",
        "ping_olive",
        "ping_gold",
        "ping_orange",
        "ping_red",
        "ping_muted",
        "can_join_row"
    };

    private sealed class ServerRowModel
    {
        public required string Key;
        public required string RecordKey;
        public required string Host;
        public required int Port;
        public int PingPort;
        public QuicPeerId? ExpectedPeerId;
        public required string Name;
        public required string Map;
        public required int Humans;
        public required int MaxHumans;
        public required string Phase;
        public required bool IsLocalProbe;
        public int ProtocolVersion = ServerMatchHost.ProtocolVersion;
        public int? PingMs;
        public bool TimedOut;
        public bool Probing = true;
        public bool Disposed;
        public bool HasValidPeerId => IsLocalProbe || (ExpectedPeerId is { IsValid: true });
        public bool IsProtocolCompatible => ProtocolVersion == ServerMatchHost.ProtocolVersion && HasValidPeerId;
    }

    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private readonly List<ServerRowModel> _rows = new();

    private ThingUiLayer? _thingUi;
    private bool _visible;
    private CancellationTokenSource? _refreshCts;
    private int _refreshSeq;
    private int _rowOrderSeq;

    private string _directoryUrl = DefaultDirectoryUrl;
    private string _dirStatus = string.Empty;
    private bool _dirStatusIsWarning;
    private string _callsign = GameSettings.DefaultCallsign;
    private bool _probeLocalhost = true;
    private string _directEndpoint = "127.0.0.1:3076";
    private string _footerError = string.Empty;
    private string? _rpkMismatchHostKey;
    private string? _selectedKey;
    private string? _lastClickedKey;
    private long _lastClickMs;

    public event Action<string, string>? JoinRequested;
    public event Action<string>? ReplaceSavedKeyRequested;
    public event Action<string>? CallsignChanged;
    public event Action? HostRequested;
    public event Action? BackRequested;

    public bool IsTextInputFocused =>
        _visible && (_thingUi?.IsSurfaceTextInputFocused(ServerBrowserSurfaceKey) ?? false);
    public int RowCount => _rows.Count;

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));

        _thingUi.RegisterSchema(BrowserStateSchema, BrowserStateMembers);
        _thingUi.RegisterSchema(BrowserRowSchema, BrowserRowMembers);

        _thingUi.RegisterSurface(BuildBrowserSurface(), HandleBrowserCommand, OnBrowserTextBlurred);
        PushBrowserState();

        if (_visible)
        {
            _thingUi.ShowSurface(ThingUiLayer.DefaultProviderId, ServerBrowserSurfaceKey, isModal: true);
        }
    }

    public override void _ExitTree()
    {
        CancelPendingRefresh();
    }

    public override void _Process(double delta)
    {
        while (_mainThreadQueue.TryDequeue(out var action))
        {
            action();
        }
    }

    public void SetCallsign(string callsign)
    {
        string sanitized = GameSettings.SanitizeCallsign(callsign);
        bool editingCallsign = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(ServerBrowserSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "sb_callsign", StringComparison.Ordinal);
        if (!editingCallsign && !string.Equals(_callsign, sanitized, StringComparison.Ordinal))
        {
            _callsign = sanitized;
            PushBrowserState();
        }
    }

    public void Configure(string directoryUrl, string callsign, string? defaultDirectEndpoint = null)
    {
        _directoryUrl = directoryUrl ?? string.Empty;
        _callsign = GameSettings.SanitizeCallsign(callsign);
        if (!string.IsNullOrWhiteSpace(defaultDirectEndpoint))
        {
            _directEndpoint = defaultDirectEndpoint.Trim();
        }
        PushBrowserState();
    }

    public void SetBrowserVisible(bool visible, bool autoRefresh = true)
    {
        _visible = visible;
        if (visible)
        {
            SetError(null);
            PushBrowserState();
            _thingUi?.ShowSurface(ThingUiLayer.DefaultProviderId, ServerBrowserSurfaceKey, isModal: true);
            if (autoRefresh)
            {
                Refresh();
            }
        }
        else
        {
            CancelPendingRefresh();
            _thingUi?.ClearSurface(ServerBrowserSurfaceKey);
        }
    }

    public void SetError(string? message)
    {
        string next = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        bool changed = !string.Equals(_footerError, next, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(next) && _rpkMismatchHostKey is not null)
        {
            _rpkMismatchHostKey = null;
            changed = true;
        }
        if (changed)
        {
            _footerError = next;
            PushBrowserState();
        }
    }

    public void SetRpkMismatch(string? hostKey, string? message)
    {
        _rpkMismatchHostKey = string.IsNullOrWhiteSpace(hostKey) ? null : hostKey.Trim();
        _footerError = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        PushBrowserState();
    }

    public void Refresh()
    {
        CancelPendingRefresh();
        int seq = ++_refreshSeq;
        _refreshCts = new CancellationTokenSource();
        CancellationToken ct = _refreshCts.Token;

        ClearRows();
        _selectedKey = null;
        _lastClickedKey = null;
        _footerError = string.Empty;
        _rpkMismatchHostKey = null;

        if (_probeLocalhost)
        {
            var localRow = new ServerRowModel
            {
                Key = "local:127.0.0.1:3076",
                RecordKey = $"{BrowserRowKeyPrefix}{_rowOrderSeq++:0000}:local",
                Host = "127.0.0.1",
                Port = 3076,
                PingPort = 3077,
                Name = "LOCALHOST (127.0.0.1:3076)",
                Map = "-",
                Humans = 0,
                MaxHumans = 12,
                Phase = "PROBING",
                IsLocalProbe = true,
                Probing = true
            };
            AddRowModel(localRow);
            _ = ProbeRowAsync(localRow, seq, ct);
        }

        string dirUrl = DirectoryBrowserClient.NormalizeBaseUrl(_directoryUrl);
        if (string.IsNullOrEmpty(dirUrl))
        {
            SetDirectoryStatus("Server directory disabled.", isWarning: true);
            return;
        }

        SetDirectoryStatus("Fetching server list...", isWarning: false);

        _ = Task.Run(async () =>
        {
            try
            {
                var servers = await DirectoryBrowserClient.FetchServersAsync(dirUrl, ct).ConfigureAwait(false);
                _mainThreadQueue.Enqueue(() =>
                {
                    if (!IsInsideTree() || seq != _refreshSeq) return;
                    OnDirectoryFetched(servers, seq, ct);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _mainThreadQueue.Enqueue(() =>
                {
                    if (!IsInsideTree() || seq != _refreshSeq) return;
                    SetDirectoryStatus($"Directory unavailable ({ShortError(ex.Message)}).", isWarning: true);
                });
            }
        }, ct);
    }

    private void OnDirectoryFetched(IReadOnlyList<DirectoryServerInfo> servers, int seq, CancellationToken ct)
    {
        if (servers.Count == 0)
        {
            SetDirectoryStatus("0 servers online.", isWarning: false);
            return;
        }

        SetDirectoryStatus($"{servers.Count} {(servers.Count == 1 ? "server" : "servers")} found — pinging...", isWarning: false);

        for (int i = 0; i < servers.Count; i++)
        {
            var s = servers[i];
            if (string.IsNullOrWhiteSpace(s.PublicHost) || s.UdpPort is < 1 or > 65535)
            {
                continue;
            }

            bool isLoopbackDefault = string.Equals(s.PublicHost, "127.0.0.1", StringComparison.Ordinal) && s.UdpPort == 3076;
            if (isLoopbackDefault)
            {
                RemoveLocalProbeRowIfPresent();
            }

            string key = $"dir:{s.ServerId:N}:{s.PublicHost}:{s.UdpPort}";
            QuicPeerId? expectedPeerId = QuicPeerId.TryParse(s.ServerPeerId, out var parsedPeerId) ? parsedPeerId : null;
            int pingPort = s.PingPort is > 0 and <= 65535
                ? s.PingPort
                : (s.UdpPort < 65535 ? s.UdpPort + 1 : 0);
            var row = new ServerRowModel
            {
                Key = key,
                RecordKey = $"{BrowserRowKeyPrefix}{_rowOrderSeq++:0000}:{s.ServerId:N}",
                Host = s.PublicHost,
                Port = s.UdpPort,
                PingPort = pingPort,
                ExpectedPeerId = expectedPeerId,
                Name = string.IsNullOrWhiteSpace(s.Name) ? $"{s.PublicHost}:{s.UdpPort}" : s.Name.Trim(),
                Map = FormatMap(s.Map),
                Humans = s.Humans,
                MaxHumans = s.MaxHumans > 0 ? s.MaxHumans : 12,
                Phase = FormatPhase(s.Phase),
                IsLocalProbe = false,
                ProtocolVersion = s.ProtocolVersion > 0 ? s.ProtocolVersion : ServerMatchHost.ProtocolVersion,
                Probing = true
            };
            AddRowModel(row);
            _ = ProbeRowAsync(row, seq, ct);
        }
    }

    private async Task ProbeRowAsync(ServerRowModel row, int seq, CancellationToken ct)
    {
        try
        {
            int probePort = row.PingPort > 0 ? row.PingPort : row.Port;
            var result = await ServerPingProbe.ProbeAsync(row.Host, probePort, TimeSpan.FromMilliseconds(1400), ct).ConfigureAwait(false);
            _mainThreadQueue.Enqueue(() =>
            {
                if (!IsInsideTree() || seq != _refreshSeq || row.Disposed || !_rows.Contains(row)) return;
                row.Probing = false;
                if (result.Success && result.Summary is { } summary)
                {
                    row.PingMs = result.RttMs;
                    row.TimedOut = false;
                    row.ProtocolVersion = summary.ProtocolVersion;
                    if (!string.IsNullOrWhiteSpace(summary.ServerName))
                    {
                        row.Name = row.IsLocalProbe
                            ? $"[LOCAL] {summary.ServerName.Trim()}"
                            : summary.ServerName.Trim();
                    }
                    row.Map = summary.MapKind == ArenaMapKind.Sion ? "SION" : "DESERT";
                    row.Humans = summary.Humans;
                    row.MaxHumans = summary.MaxHumans > 0 ? summary.MaxHumans : 12;
                    row.Phase = summary.Phase switch
                    {
                        MatchPhase.Lobby => "LOBBY",
                        MatchPhase.Completed => "COMPLETE",
                        _ => "IN-MATCH"
                    };
                }
                else
                {
                    row.PingMs = null;
                    row.TimedOut = true;
                    if (row.IsLocalProbe)
                    {
                        row.Phase = "OFFLINE";
                    }
                }
                PushRowState(row);
                PushBrowserState();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            _mainThreadQueue.Enqueue(() =>
            {
                if (!IsInsideTree() || seq != _refreshSeq || row.Disposed || !_rows.Contains(row)) return;
                row.Probing = false;
                row.PingMs = null;
                row.TimedOut = true;
                PushRowState(row);
                PushBrowserState();
            });
        }
    }

    private void CancelPendingRefresh()
    {
        _refreshSeq++;
        if (_refreshCts is not null)
        {
            try { _refreshCts.Cancel(); } catch { }
            _refreshCts.Dispose();
            _refreshCts = null;
        }
        while (_mainThreadQueue.TryDequeue(out _)) { }
    }

    private void ClearRows()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].Disposed = true;
        }
        _rows.Clear();
        _rowOrderSeq = 0;
        _thingUi?.PurgeRecords(ThingUiLayer.DefaultProviderId, BrowserRowSchema);
    }

    private void RemoveLocalProbeRowIfPresent()
    {
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            if (!_rows[i].IsLocalProbe) continue;
            var row = _rows[i];
            row.Disposed = true;
            _rows.RemoveAt(i);
            // Deleting individual row records avoids re-emitting remaining rows
            if (_thingUi is not null)
            {
                _thingUi.PurgeRecords(ThingUiLayer.DefaultProviderId, BrowserRowSchema);
                for (int k = 0; k < _rows.Count; k++)
                {
                    PushRowState(_rows[k]);
                }
            }
        }
    }

    private void AddRowModel(ServerRowModel row)
    {
        _rows.Add(row);
        PushRowState(row);
    }

    private void SelectRowByKey(string key)
    {
        ServerRowModel? clicked = null;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (string.Equals(_rows[i].Key, key, StringComparison.Ordinal))
            {
                clicked = _rows[i];
                break;
            }
        }
        if (clicked is null)
        {
            return;
        }

        long nowMs = System.Environment.TickCount64;
        bool doubleClick = string.Equals(_lastClickedKey, key, StringComparison.Ordinal) &&
                           (nowMs - _lastClickMs) <= 450;
        _lastClickedKey = key;
        _lastClickMs = nowMs;

        _selectedKey = clicked.Key;
        bool endpointFocused = _thingUi is not null &&
            _thingUi.IsSurfaceTextInputFocused(ServerBrowserSurfaceKey) &&
            string.Equals(_thingUi.FocusedInputNodeId, "sb_direct_endpoint", StringComparison.Ordinal);
        if (!endpointFocused)
        {
            _directEndpoint = $"{clicked.Host}:{clicked.Port}";
        }

        for (int i = 0; i < _rows.Count; i++)
        {
            PushRowState(_rows[i]);
        }
        PushBrowserState();

        if (doubleClick)
        {
            JoinRowByKey(clicked.Key);
        }
    }

    private static bool CanJoinRow(ServerRowModel row) =>
        !row.Probing && !row.TimedOut && row.IsProtocolCompatible;

    private void PushRowState(ServerRowModel row)
    {
        if (_thingUi is null || row.Disposed)
        {
            return;
        }

        bool selected = string.Equals(_selectedKey, row.Key, StringComparison.Ordinal);
        bool incompatible = (!row.Probing && !row.TimedOut && row.ProtocolVersion != ServerMatchHost.ProtocolVersion) || !row.HasValidPeerId;
        bool mutedName = incompatible || (row.TimedOut && row.IsLocalProbe);
        string displayPhase = !row.HasValidPeerId
            ? "UNVERIFIED"
            : ((!row.Probing && !row.TimedOut && row.ProtocolVersion != ServerMatchHost.ProtocolVersion) ? $"v{row.ProtocolVersion} (INCOMPATIBLE)" : row.Phase);

        int phaseKind = incompatible ? 3 : row.Phase switch
        {
            "LOBBY" => 0,
            "IN-MATCH" => 1,
            "OFFLINE" => 4,
            _ => 2
        };

        string pingText;
        int pingKind; // 0=olive, 1=gold, 2=orange, 3=red, 4=muted
        if (row.Probing)
        {
            pingText = "...";
            pingKind = 4;
        }
        else if (row.PingMs is int ms)
        {
            pingText = $"{ms} ms";
            pingKind = ms < 70 ? 0 : (ms < 150 ? 1 : 2);
        }
        else
        {
            pingText = "TIMEOUT";
            pingKind = 3;
        }

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, BrowserRowSchema, row.RecordKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(BrowserRowMembers.Length);
            WS(ref w, row.Key);
            WS(ref w, row.Name);
            WS(ref w, row.Map);
            WS(ref w, $"{row.Humans}/{row.MaxHumans}");
            WS(ref w, displayPhase);
            WS(ref w, pingText);
            WS(ref w, $"{row.Host}:{row.Port}");
            WB(ref w, selected);
            WB(ref w, !selected);
            WB(ref w, !mutedName);
            WB(ref w, mutedName);
            WB(ref w, phaseKind == 0);
            WB(ref w, phaseKind == 1);
            WB(ref w, phaseKind == 2);
            WB(ref w, phaseKind == 3);
            WB(ref w, phaseKind == 4);
            WB(ref w, pingKind == 0);
            WB(ref w, pingKind == 1);
            WB(ref w, pingKind == 2);
            WB(ref w, pingKind == 3);
            WB(ref w, pingKind == 4);
            WB(ref w, CanJoinRow(row));
            if (written != BrowserRowMembers.Length)
            {
                throw new InvalidOperationException($"BrowserRow state mismatch: wrote {written}, schema {BrowserRowMembers.Length}.");
            }
        });
    }

    private void PushBrowserState()
    {
        if (_thingUi is null)
        {
            return;
        }

        bool hasErr = !string.IsNullOrEmpty(_footerError);
        bool canReplaceKey = !string.IsNullOrEmpty(_rpkMismatchHostKey);

        _thingUi.AdmitStateArray(ThingUiLayer.DefaultProviderId, BrowserStateSchema, BrowserStateKey, (ref MessagePackWriter w) =>
        {
            int written = 0;
            void WB(ref MessagePackWriter wr, bool v) { wr.Write(v); written++; }
            void WS(ref MessagePackWriter wr, string v) { wr.Write(v); written++; }

            w.WriteArrayHeader(BrowserStateMembers.Length);
            WS(ref w, _dirStatus);
            WB(ref w, _dirStatusIsWarning);
            WB(ref w, !_dirStatusIsWarning);
            WS(ref w, _callsign);
            WB(ref w, _probeLocalhost);
            WS(ref w, _directEndpoint);
            WS(ref w, _footerError);
            WB(ref w, hasErr);
            WB(ref w, canReplaceKey);
            if (written != BrowserStateMembers.Length)
            {
                throw new InvalidOperationException($"BrowserState mismatch: wrote {written}, schema {BrowserStateMembers.Length}.");
            }
        });
    }

    private void OnBrowserTextBlurred(string nodeId, string text)
    {
        string raw = text ?? string.Empty;
        switch (nodeId)
        {
            case "sb_callsign":
            {
                string sanitized = GameSettings.SanitizeCallsign(raw);
                bool stateChanged = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
                bool draftDiverged = !string.Equals(raw, sanitized, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _callsign = sanitized;
                    PushBrowserState();
                }
                if (draftDiverged)
                {
                    _thingUi?.ResetActiveSurfaceDrafts();
                }
                CallsignChanged?.Invoke(sanitized);
                break;
            }
            case "sb_direct_endpoint":
            {
                string trimmed = raw.Trim();
                if (trimmed.Length > 256) trimmed = trimmed[..256];
                if (!string.Equals(_directEndpoint, trimmed, StringComparison.Ordinal))
                {
                    _directEndpoint = trimmed;
                    PushBrowserState();
                }
                if (!string.Equals(raw, trimmed, StringComparison.Ordinal))
                {
                    _thingUi?.ResetActiveSurfaceDrafts();
                }
                break;
            }
        }
    }

    private CommandResult HandleBrowserCommand(CommandInvocation inv)
    {
        ApplyCapturedCallsignIfPresent(inv, notifyChanged: inv.Command == "sb_submit_callsign");
        if (TryGetCapturedText(inv, "sb_direct_endpoint", out string? rawEp))
        {
            string trimmed = (rawEp ?? string.Empty).Trim();
            if (trimmed.Length > 256) trimmed = trimmed[..256];
            _directEndpoint = trimmed;
        }

        switch (inv.Command)
        {
            case "sb_submit_callsign":
                PushBrowserState();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_toggle_probe_local":
                if (TryGetCapturedBool(inv, "sb_probe_local", out bool val))
                {
                    _probeLocalhost = val;
                    Refresh();
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_refresh":
                Refresh();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_host":
                HostRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_back":
                BackRequested?.Invoke();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_select_row":
                if (inv.Items.Length > 0)
                {
                    SelectRowByKey(inv.Items[0]);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);

            case "sb_submit_direct":
            case "sb_direct_connect":
                JoinDirect();
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_join_row":
                if (inv.Items.Length > 0)
                {
                    JoinRowByKey(inv.Items[0]);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            case "sb_replace_key":
                if (!string.IsNullOrWhiteSpace(_rpkMismatchHostKey))
                {
                    string hostKey = _rpkMismatchHostKey;
                    _rpkMismatchHostKey = null;
                    _footerError = string.Empty;
                    PushBrowserState();
                    ReplaceSavedKeyRequested?.Invoke(hostKey);
                }
                return CommandResult.Completed(inv, 1, null, clearDrafts: true, null);

            default:
                return CommandResult.Completed(inv, 1, null, clearDrafts: false, null);
        }
    }

    private void ApplyCapturedCallsignIfPresent(CommandInvocation inv, bool notifyChanged)
    {
        if (TryGetCapturedText(inv, "sb_callsign", out string? raw))
        {
            string sanitized = GameSettings.SanitizeCallsign(raw);
            bool changed = !string.Equals(_callsign, sanitized, StringComparison.Ordinal);
            _callsign = sanitized;
            if (changed)
            {
                PushBrowserState();
            }
            if (changed || notifyChanged)
            {
                CallsignChanged?.Invoke(sanitized);
            }
        }
    }

    private void JoinRowByKey(string key)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            if (string.Equals(row.Key, key, StringComparison.Ordinal))
            {
                if (!row.Probing && !row.TimedOut && row.ProtocolVersion != ServerMatchHost.ProtocolVersion)
                {
                    SetError($"Server uses protocol v{row.ProtocolVersion}; this client requires v{ServerMatchHost.ProtocolVersion}. Download the latest build at https://rtd.gamecult.org");
                    return;
                }
                if (!row.IsLocalProbe)
                {
                    if (row.ExpectedPeerId is not { IsValid: true } pin)
                    {
                        SetError("Server identity missing; cannot verify server.");
                        return;
                    }
                    SetRpkMismatch(null, null);
                    JoinRequested?.Invoke($"{KnownHostsStore.CanonicalKey(row.Host, row.Port)}@{pin.ToHex()}", _callsign);
                    return;
                }
                SetRpkMismatch(null, null);
                JoinRequested?.Invoke($"{row.Host}:{row.Port}", _callsign);
                return;
            }
        }
    }

    private void JoinDirect()
    {
        string ep = _directEndpoint.Trim();
        if (string.IsNullOrEmpty(ep))
        {
            SetError("Enter host:port to connect directly.");
            return;
        }
        if (!EndpointPinParser.TryParse(ep, Main.DefaultNetPort, out _, out string? parseErr))
        {
            SetError(parseErr ?? "Invalid endpoint. Use host:port.");
            return;
        }
        SetRpkMismatch(null, null);
        JoinRequested?.Invoke(ep, _callsign);
    }

    private void SetDirectoryStatus(string message, bool isWarning)
    {
        _dirStatus = message;
        _dirStatusIsWarning = isWarning;
        PushBrowserState();
    }

    private static string FormatMap(string? map) =>
        string.Equals(map, "sion", StringComparison.OrdinalIgnoreCase) ? "SION" : "DESERT";

    private static string FormatPhase(string? phase)
    {
        if (string.Equals(phase, "Lobby", StringComparison.OrdinalIgnoreCase)) return "LOBBY";
        if (string.Equals(phase, "Completed", StringComparison.OrdinalIgnoreCase)) return "COMPLETE";
        return "IN-MATCH";
    }

    private static string ShortError(string msg)
    {
        if (string.IsNullOrWhiteSpace(msg)) return "unreachable";
        string oneLine = msg.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length > 64 ? oneLine[..64] + "..." : oneLine;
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

    public static SurfaceDocument BuildBrowserSurface()
    {
        var st = new StateRef(ThingUiLayer.DefaultProviderId, BrowserStateSchema, BrowserStateKey);

        var titleCol = Col("sb_title_col", new ThingNode[]
        {
            Label("sb_title", "SERVER BROWSER", "heading_lg_cyan")
        }, gap: 2.0, grow: 1.0, shrink: 1.0, basis: Px(0.0));

        var headerRow = Row("sb_hdr_row", new ThingNode[]
        {
            titleCol,
            ImperialButton("sb_btn_refresh", "REFRESH", "sb_refresh", ImperialThingPalette.CyanCol, minHeight: 34.0, textStyle: "button_sm", width: 108.0),
            ImperialButton("sb_btn_host", "HOST", "sb_host", ImperialThingPalette.GoldCol, minHeight: 34.0, textStyle: "button_sm", width: 92.0),
            ImperialButton("sb_btn_back", "BACK", "sb_back", ImperialThingPalette.OrangeCol, minHeight: 34.0, textStyle: "button_sm", width: 92.0)
        }, gap: 10.0);

        var statusBox = new BoxNode(
            Common("sb_dir_status_box"),
            MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[]
            {
                BoundLabel("sb_dir_status_warn", st, "dir_status", "body_orange", visible: StateBindBool(st, "dir_status_warn")),
                BoundLabel("sb_dir_status_ok", st, "dir_status", "body_olive", visible: StateBindBool(st, "dir_status_ok"))
            });

        var subRow = Row("sb_sub_row", new ThingNode[]
        {
            statusBox,
            Label("sb_call_lbl", "CALLSIGN", "caption"),
            TextInputField("sb_callsign", GameSettings.DefaultCallsign, StateBindText(st, "callsign"), "sb_submit_callsign", minHeight: 24.0, width: 150.0),
            ToggleRow("sb_probe_local", "Show Local Server (127.0.0.1:3076)", st, "probe_localhost", "sb_toggle_probe_local", "body_sm")
        }, gap: 12.0);

        var colHeader = Row("sb_col_hdr", new ThingNode[]
        {
            new BoxNode(Common("sb_ch_name_box"), MakeStyle(grow: 1.0, shrink: 1.0, basis: Px(0.0)), EmptyPaint, new RoleGroup(), new ThingNode[] { Label("sb_ch_name", "SERVER NAME", "caption") }),
            FixedLabel("sb_ch_map", "MAP", 96.0, "caption"),
            FixedLabel("sb_ch_players", "PLAYERS", 90.0, "caption"),
            FixedLabel("sb_ch_phase", "PHASE", 112.0, "caption"),
            FixedLabel("sb_ch_ping", "PING", 100.0, "caption"),
            FixedLabel("sb_ch_ep", "ENDPOINT", 175.0, "caption"),
            FixedLabel("sb_ch_action", string.Empty, 76.0, "caption")
        }, gap: 8.0, padding: Pad(16.0, 0.0));

        var rowContent = new BoxNode(
            Common("sb_row_inner"),
            MakeStyle(
                direction: new DirectionRow(),
                gapX: 8.0,
                padding: Pad(10.0, 6.0),
                minHeight: Px(34.0),
                alignItems: new ItemAlignCenter(),
                grow: 1.0),
            new Paint(
                ImperialThingPalette.BgInner,
                new Border(ImperialThingPalette.WithAlpha(ImperialThingPalette.BorderCol, 178), 1.0),
                0.0),
            new RoleListItem(),
            new ThingNode[]
            {
                new BoxNode(
                    Common("sb_row_sel_bg", StateBindBool(ItemState, "is_selected")),
                    MakeStyle(position: new PositionAbsolute(), inset: ZeroEdges),
                    new Paint(ImperialThingPalette.BgPressed, new Border(ImperialThingPalette.OliveCol, 2.0), 0.0),
                    new RoleGroup(),
                    Array.Empty<ThingNode>()),

                new BoxNode(
                    Common("sb_row_name_box"),
                    MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("sb_row_name_l", ItemState, "name", "body", visible: StateBindBool(ItemState, "name_light")),
                        BoundLabel("sb_row_name_m", ItemState, "name", "body_muted", visible: StateBindBool(ItemState, "name_muted"))
                    }),

                FixedBoundLabel("sb_row_map", ItemState, "map", 96.0, "body_olive"),
                FixedBoundLabel("sb_row_players", ItemState, "players", 90.0, "body_sm"),

                new BoxNode(
                    Common("sb_row_phase_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(112.0), minWidth: Px(112.0), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("sb_row_ph_ol", ItemState, "phase", "body_olive", visible: StateBindBool(ItemState, "phase_olive")),
                        BoundLabel("sb_row_ph_gd", ItemState, "phase", "body_gold", visible: StateBindBool(ItemState, "phase_gold")),
                        BoundLabel("sb_row_ph_cy", ItemState, "phase", "body_cyan", visible: StateBindBool(ItemState, "phase_cyan")),
                        BoundLabel("sb_row_ph_rd", ItemState, "phase", "body_red", visible: StateBindBool(ItemState, "phase_red")),
                        BoundLabel("sb_row_ph_mt", ItemState, "phase", "body_muted", visible: StateBindBool(ItemState, "phase_muted"))
                    }),

                new BoxNode(
                    Common("sb_row_ping_box"),
                    MakeStyle(direction: new DirectionRow(), width: Px(100.0), minWidth: Px(100.0), alignItems: new ItemAlignCenter(), shrink: 0.0),
                    EmptyPaint,
                    new RoleGroup(),
                    new ThingNode[]
                    {
                        BoundLabel("sb_row_pg_ol", ItemState, "ping", "body_olive", visible: StateBindBool(ItemState, "ping_olive")),
                        BoundLabel("sb_row_pg_gd", ItemState, "ping", "body_gold", visible: StateBindBool(ItemState, "ping_gold")),
                        BoundLabel("sb_row_pg_or", ItemState, "ping", "body_orange", visible: StateBindBool(ItemState, "ping_orange")),
                        BoundLabel("sb_row_pg_rd", ItemState, "ping", "body_red", visible: StateBindBool(ItemState, "ping_red")),
                        BoundLabel("sb_row_pg_mt", ItemState, "ping", "body_muted", visible: StateBindBool(ItemState, "ping_muted"))
                    }),

                FixedBoundLabel("sb_row_ep", ItemState, "endpoint", 175.0, "caption")
            });

        var rowSelectBtn = new ButtonNode(
            Common("sb_row_btn"),
            new ThingNode[] { rowContent },
            CmdRef("sb_select_row"),
            AlwaysEnabled);

        var rowSelectSlot = new BoxNode(
            Common("sb_row_btn_slot"),
            MakeStyle(
                direction: new DirectionColumn(),
                alignItems: new ItemAlignStretch(),
                grow: 1.0,
                shrink: 1.0,
                basis: Px(0.0)),
            EmptyPaint,
            new RoleGroup(),
            new ThingNode[] { rowSelectBtn });

        var rowJoinBtn = ImperialButton(
            "sb_row_join",
            "JOIN",
            "sb_join_row",
            ImperialThingPalette.OliveCol,
            minHeight: 34.0,
            textStyle: "button_sm",
            width: 76.0,
            enabled: StateBindBool(ItemState, "can_join_row"));

        var rowTemplate = Row(
            "sb_row_item",
            new ThingNode[] { rowSelectSlot, rowJoinBtn },
            gap: 8.0,
            alignItems: new ItemAlignCenter());

        var scrollList = ScrollCol(
            "sb_list_scroll",
            new ThingNode[]
            {
                Repeat(
                    "sb_rows_repeat",
                    new RecordsSource(ThingUiLayer.DefaultProviderId, BrowserRowSchema, BrowserRowKeyPrefix),
                    "key",
                    rowTemplate)
            },
            gap: 4.0,
            padding: Pad(6.0),
            paint: new Paint(
                ImperialThingPalette.WithAlpha(ImperialThingPalette.BgDark, 184),
                new Border(ImperialThingPalette.BorderCol, 1.0),
                0.0));

        var footerRow = Row("sb_footer_row", new ThingNode[]
        {
            Label("sb_ep_lbl", "DIRECT HOST:PORT", "body_muted"),
            TextInputField("sb_direct_endpoint", "127.0.0.1:3076", StateBindText(st, "direct_endpoint"), "sb_submit_direct", minHeight: 24.0, width: 240.0),
            ImperialButton("sb_btn_direct", "DIRECT CONNECT", "sb_direct_connect", ImperialThingPalette.OrangeCol, minHeight: 34.0, textStyle: "button_sm", width: 150.0)
        }, gap: 10.0);

        var errorRow = Row("sb_err_row", new ThingNode[]
        {
            new BoxNode(
                Common("sb_err_box"),
                MakeStyle(direction: new DirectionRow(), grow: 1.0, shrink: 1.0, basis: Px(0.0), alignItems: new ItemAlignCenter()),
                EmptyPaint,
                new RoleGroup(),
                new ThingNode[]
                {
                    BoundLabel("sb_footer_err", st, "footer_error", "body_red", wrap: true)
                }),
            ImperialButton("sb_btn_replace_key", "REPLACE SAVED KEY", "sb_replace_key", ImperialThingPalette.RedCol, minHeight: 30.0, textStyle: "button_sm", width: 175.0, visible: StateBindBool(st, "can_replace_key"))
        }, gap: 10.0, visible: StateBindBool(st, "show_footer_error"));

        var panel = ImperialPanel(
            "sb_panel",
            ImperialThingPalette.CyanCol,
            new ThingNode[]
            {
                headerRow,
                subRow,
                Divider("sb_div1"),
                colHeader,
                scrollList,
                Divider("sb_div2"),
                footerRow,
                errorRow
            },
            gap: 10.0,
            padH: 18.0,
            padV: 16.0,
            bgAlpha: 237,
            borderWidth: 2.0,
            cornerLen: 18.0,
            width: Px(1060.0),
            height: Px(580.0));

        var scrim = Col(
            "sb_scrim",
            new ThingNode[] { panel },
            width: Pct(100.0),
            height: Pct(100.0),
            alignItems: new ItemAlignCenter(),
            justifyContent: new ContentAlignCenter(),
            paint: new Paint(new Rgba(8, 10, 8, 107), null, 0.0),
            role: new RoleDialog());

        return new SurfaceDocument(
            ThingUiLayer.DefaultProviderId,
            "server_browser",
            version: 1,
            title: "Server Browser",
            root: scrim,
            commands: new[]
            {
                Cmd("sb_submit_callsign", "sb_callsign"),
                Cmd("sb_toggle_probe_local", "sb_probe_local"),
                Cmd("sb_refresh", "sb_callsign"),
                Cmd("sb_host", "sb_callsign"),
                Cmd("sb_back", "sb_callsign"),
                Cmd("sb_select_row"),
                Cmd("sb_join_row", "sb_callsign"),
                Cmd("sb_submit_direct", "sb_callsign", "sb_direct_endpoint"),
                Cmd("sb_direct_connect", "sb_callsign", "sb_direct_endpoint"),
                Cmd("sb_replace_key", "sb_callsign", "sb_direct_endpoint")
            });
    }
}
