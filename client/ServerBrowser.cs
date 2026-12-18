using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;
using GameCult.Thing.Contract;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Public Yggdrasil directory server browser with live non-blocking UDP <c>RTDP</c>
/// ping probes, optional <c>127.0.0.1:3076</c> localhost probe, and direct <c>IP:Port</c> join —
/// rendered via Thing 2 (<c>thing-ffi</c>) on the shared <see cref="ThingUiLayer"/> <see cref="HbGpuCanvas"/>.
/// </summary>
public sealed partial class ServerBrowser : Godot.Node, IServerBrowserUi
{
    public const string DefaultDirectoryUrl = "https://eureka.gamecult.org/rtd-directory";
    public static readonly string ServerBrowserSurfaceKey = ServerBrowserSurfaceBuilder.ServerBrowserSurfaceKey;

    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private readonly ServerBrowserController _controller = new(Main.DefaultNetPort);

    private ThingUiLayer? _thingUi;
    private bool _visible;
    private CancellationTokenSource? _refreshCts;
    private int _refreshSeq;
    private string _directoryUrl = DefaultDirectoryUrl;

    public ServerBrowser()
    {
        _controller.JoinRequested += (ep, cs) => JoinRequested?.Invoke(ep, cs);
        _controller.ReconnectRequested += (ep, cs, tok) => ReconnectRequested?.Invoke(ep, cs, tok);
        _controller.ReplaceSavedKeyRequested += key => ReplaceSavedKeyRequested?.Invoke(key);
        _controller.CallsignChanged += cs => CallsignChanged?.Invoke(cs);
        _controller.HostRequested += () => HostRequested?.Invoke();
        _controller.BackRequested += () => BackRequested?.Invoke();
        _controller.RefreshRequested += Refresh;
    }

    public event Action<string, string>? JoinRequested;
    public event Action<string, string, Guid>? ReconnectRequested;
    public event Action<string>? ReplaceSavedKeyRequested;
    public event Action<string>? CallsignChanged;
    public event Action? HostRequested;
    public event Action? BackRequested;

    public bool IsTextInputFocused =>
        _visible && (_thingUi?.IsSurfaceTextInputFocused(ServerBrowserSurfaceKey) ?? false);
    public int RowCount => _controller.Rows.Count;

    public void BindThingUi(ThingUiLayer thingUi)
    {
        _thingUi = thingUi ?? throw new ArgumentNullException(nameof(thingUi));
        _controller.AttachUi(this);

        _thingUi.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserStateSchema, ServerBrowserSurfaceBuilder.BrowserStateMembers);
        _thingUi.RegisterSchema(ServerBrowserSurfaceBuilder.BrowserRowSchema, ServerBrowserSurfaceBuilder.BrowserRowMembers);

        _thingUi.RegisterSurface(BuildBrowserSurface(), _controller.HandleBrowserCommand, _controller.OnBrowserTextBlurred);
        _controller.PushBrowserState();

        if (_visible)
        {
            _thingUi.ShowSurface(ServerBrowserSurfaceBuilder.DefaultProviderId, ServerBrowserSurfaceKey, isModal: true);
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

    public void SetCallsign(string callsign) => _controller.SetCallsign(callsign);

    public void Configure(string directoryUrl, string callsign, string? defaultDirectEndpoint = null)
    {
        _directoryUrl = directoryUrl ?? string.Empty;
        _controller.ConfigureCallsignAndDirectEndpoint(callsign, defaultDirectEndpoint);
    }

    public void SetBrowserVisible(bool visible, bool autoRefresh = true)
    {
        _visible = visible;
        if (visible)
        {
            SetError(null);
            _controller.PushBrowserState();
            _thingUi?.ShowSurface(ServerBrowserSurfaceBuilder.DefaultProviderId, ServerBrowserSurfaceKey, isModal: true);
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

    public void SetError(string? message) => _controller.SetError(message);

    public void SetRpkMismatch(string? hostKey, string? message) => _controller.SetRpkMismatch(hostKey, message);

    public void SetReconnectAvailable(string? endpoint, Guid token) => _controller.SetReconnectAvailable(endpoint, token);

    public void Refresh()
    {
        CancelPendingRefresh();
        int seq = ++_refreshSeq;
        _refreshCts = new CancellationTokenSource();
        CancellationToken ct = _refreshCts.Token;

        _controller.ResetForRefresh();

        if (_controller.ProbeLocalhost)
        {
            var localRow = new ServerBrowserRowModel
            {
                Key = $"local:127.0.0.1:{Main.DefaultNetPort}",
                RecordKey = _controller.NextRowRecordKey("local"),
                Host = "127.0.0.1",
                Port = Main.DefaultNetPort,
                PingPort = Main.DefaultNetPort + 1,
                Name = $"LOCALHOST (127.0.0.1:{Main.DefaultNetPort})",
                Map = "-",
                Humans = 0,
                MaxHumans = 12,
                Phase = "PROBING",
                IsLocalProbe = true,
                Probing = true
            };
            _controller.AddRow(localRow);
            _ = ProbeRowAsync(localRow, seq, ct);
        }

        string dirUrl = DirectoryBrowserClient.NormalizeBaseUrl(_directoryUrl);
        if (string.IsNullOrEmpty(dirUrl))
        {
            _controller.SetDirectoryStatus("Server directory disabled.", isWarning: true);
            return;
        }

        _controller.SetDirectoryStatus("Fetching server list...", isWarning: false);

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
                    _controller.SetDirectoryStatus($"Directory unavailable ({ServerBrowserSurfaceBuilder.ShortError(ex.Message)}).", isWarning: true);
                });
            }
        }, ct);
    }

    private void OnDirectoryFetched(IReadOnlyList<DirectoryServerInfo> servers, int seq, CancellationToken ct)
    {
        if (servers.Count == 0)
        {
            _controller.SetDirectoryStatus("0 servers online.", isWarning: false);
            return;
        }

        _controller.SetDirectoryStatus($"{servers.Count} {(servers.Count == 1 ? "server" : "servers")} found — pinging...", isWarning: false);

        for (int i = 0; i < servers.Count; i++)
        {
            var s = servers[i];
            if (string.IsNullOrWhiteSpace(s.PublicHost) || s.UdpPort is < 1 or > 65535)
            {
                continue;
            }

            bool isLoopbackDefault = string.Equals(s.PublicHost, "127.0.0.1", StringComparison.Ordinal) && s.UdpPort == Main.DefaultNetPort;
            if (isLoopbackDefault)
            {
                _controller.RemoveLocalProbeRowIfPresent();
            }

            string key = $"dir:{s.ServerId:N}:{s.PublicHost}:{s.UdpPort}";
            QuicPeerId? expectedPeerId = QuicPeerId.TryParse(s.ServerPeerId, out var parsedPeerId) ? parsedPeerId : null;
            int pingPort = s.PingPort is > 0 and <= 65535
                ? s.PingPort
                : (s.UdpPort < 65535 ? s.UdpPort + 1 : 0);
            var row = new ServerBrowserRowModel
            {
                Key = key,
                RecordKey = _controller.NextRowRecordKey(s.ServerId.ToString("N")),
                Host = s.PublicHost,
                Port = s.UdpPort,
                PingPort = pingPort,
                ExpectedPeerId = expectedPeerId,
                Name = string.IsNullOrWhiteSpace(s.Name) ? $"{s.PublicHost}:{s.UdpPort}" : s.Name.Trim(),
                Map = ServerBrowserSurfaceBuilder.FormatMap(s.Map),
                Humans = s.Humans,
                MaxHumans = s.MaxHumans > 0 ? s.MaxHumans : 12,
                Phase = ServerBrowserSurfaceBuilder.FormatPhase(s.Phase),
                IsLocalProbe = false,
                ProtocolVersion = s.ProtocolVersion > 0 ? s.ProtocolVersion : ServerMatchHost.ProtocolVersion,
                Probing = true
            };
            _controller.AddRow(row);
            _ = ProbeRowAsync(row, seq, ct);
        }
    }

    private async Task ProbeRowAsync(ServerBrowserRowModel row, int seq, CancellationToken ct)
    {
        try
        {
            int probePort = row.PingPort > 0 ? row.PingPort : row.Port;
            var result = await ServerPingProbe.ProbeAsync(row.Host, probePort, TimeSpan.FromMilliseconds(1400), ct).ConfigureAwait(false);
            _mainThreadQueue.Enqueue(() =>
            {
                if (!IsInsideTree() || seq != _refreshSeq || row.Disposed || !_controller.ContainsRow(row)) return;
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
                _controller.PushRowState(row);
                _controller.PushBrowserState();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            _mainThreadQueue.Enqueue(() =>
            {
                if (!IsInsideTree() || seq != _refreshSeq || row.Disposed || !_controller.ContainsRow(row)) return;
                row.Probing = false;
                row.PingMs = null;
                row.TimedOut = true;
                _controller.PushRowState(row);
                _controller.PushBrowserState();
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

    public static SurfaceDocument BuildBrowserSurface() => ServerBrowserSurfaceBuilder.BuildBrowserSurface();

    void IServerBrowserUi.AdmitStateArray(string providerId, string schemaId, string key, MessagePackStateWriter writeArray) =>
        _thingUi?.AdmitStateArray(providerId, schemaId, key, writeArray);

    void IServerBrowserUi.PurgeRecords(string providerId, string schemaId) =>
        _thingUi?.PurgeRecords(providerId, schemaId);

    bool IServerBrowserUi.IsNodeTextInputFocused(string surfaceKey, string nodeId) =>
        _thingUi is not null &&
        _thingUi.IsSurfaceTextInputFocused(surfaceKey) &&
        string.Equals(_thingUi.FocusedInputNodeId, nodeId, StringComparison.Ordinal);

    void IServerBrowserUi.ResetActiveSurfaceDrafts() =>
        _thingUi?.ResetActiveSurfaceDrafts();
}
