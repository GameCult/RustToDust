using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RustToDust.Net
{
    public sealed record DirectoryServerInfo(
        Guid ServerId,
        string Name,
        string PublicHost,
        int UdpPort,
        string Map,
        int Seed,
        int Humans,
        int MaxHumans,
        string Phase,
        int Wave,
        int ProtocolVersion,
        bool HasPassword,
        DateTimeOffset ExpiresAtUtc,
        string? ServerPeerId = null,
        int PingPort = 0);

    public readonly record struct DirectoryHeartbeatSnapshot(
        string Name,
        string PublicHost,
        int UdpPort,
        string Map,
        int Seed,
        int Humans,
        int MaxHumans,
        string Phase,
        int Wave,
        int ProtocolVersion = ServerMatchHost.ProtocolVersion,
        bool HasPassword = false,
        string? ServerPeerId = null,
        int PingPort = 0);

    public static class DirectoryBrowserClient
    {
        private static readonly HttpClient SharedHttp = new()
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public static string NormalizeBaseUrl(string directoryBaseUrl)
        {
            string trimmed = (directoryBaseUrl ?? string.Empty).Trim();
            while (trimmed.EndsWith('/'))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }
            return trimmed;
        }

        public static async Task<IReadOnlyList<DirectoryServerInfo>> FetchServersAsync(
            string directoryBaseUrl,
            CancellationToken ct = default,
            HttpClient? httpClient = null)
        {
            string baseUrl = NormalizeBaseUrl(directoryBaseUrl);
            if (string.IsNullOrEmpty(baseUrl))
            {
                return Array.Empty<DirectoryServerInfo>();
            }

            HttpClient client = httpClient ?? SharedHttp;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/servers");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var list = await resp.Content.ReadFromJsonAsync<List<DirectoryServerInfo>>(JsonOptions, ct).ConfigureAwait(false);
            return list ?? (IReadOnlyList<DirectoryServerInfo>)Array.Empty<DirectoryServerInfo>();
        }
    }

    public sealed class DirectoryReporter : IDisposable, IAsyncDisposable
    {
        private sealed record HeartbeatBody(
            Guid? ServerId,
            string? LeaseToken,
            string Name,
            string? PublicHost,
            int UdpPort,
            string Map,
            int Seed,
            int Humans,
            int MaxHumans,
            string Phase,
            int Wave,
            int ProtocolVersion,
            bool HasPassword,
            string? ServerPeerId,
            int PingPort);

        private sealed class HeartbeatAck
        {
            public Guid ServerId { get; set; }
            public string LeaseToken { get; set; } = string.Empty;
            public int TtlSeconds { get; set; }
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string _baseUrl;
        private readonly Func<DirectoryHeartbeatSnapshot> _snapshotProvider;
        private readonly TimeSpan _heartbeatInterval;
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _wakeSignal = new(0, 1);
        private readonly object _leaseGate = new();
        private readonly Task _loopTask;

        private Guid? _serverId;
        private string? _leaseToken;
        private int _disposed;

        public DirectoryReporter(
            string directoryBaseUrl,
            Func<DirectoryHeartbeatSnapshot> snapshotProvider,
            TimeSpan? heartbeatInterval = null,
            HttpClient? httpClient = null)
        {
            _baseUrl = DirectoryBrowserClient.NormalizeBaseUrl(directoryBaseUrl);
            if (string.IsNullOrEmpty(_baseUrl))
            {
                throw new ArgumentException("Directory base URL cannot be empty.", nameof(directoryBaseUrl));
            }
            _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
            _heartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(10);
            if (httpClient is not null)
            {
                _http = httpClient;
                _ownsHttp = false;
            }
            else
            {
                _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                _ownsHttp = true;
            }

            _loopTask = Task.Run(RunLoopAsync);
        }

        public Guid? CurrentServerId
        {
            get
            {
                lock (_leaseGate)
                {
                    return _serverId;
                }
            }
        }

        public string? LastError { get; private set; }

        public void NotifyChanged()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                if (_wakeSignal.CurrentCount == 0)
                {
                    _wakeSignal.Release();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SemaphoreFullException)
            {
            }
        }

        private async Task RunLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                await SendHeartbeatOnceAsync(_cts.Token).ConfigureAwait(false);

                try
                {
                    bool woken = await _wakeSignal.WaitAsync(_heartbeatInterval, _cts.Token).ConfigureAwait(false);
                    if (woken && !_cts.IsCancellationRequested)
                    {
                        await Task.Delay(250, _cts.Token).ConfigureAwait(false);
                        while (_wakeSignal.CurrentCount > 0)
                        {
                            _wakeSignal.Wait(0);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task SendHeartbeatOnceAsync(CancellationToken ct)
        {
            try
            {
                var snap = _snapshotProvider();
                Guid? curServerId;
                string? curLeaseToken;
                lock (_leaseGate)
                {
                    curServerId = _serverId;
                    curLeaseToken = _leaseToken;
                }

                var body = new HeartbeatBody(
                    curServerId,
                    curLeaseToken,
                    snap.Name,
                    snap.PublicHost,
                    snap.UdpPort,
                    snap.Map,
                    snap.Seed,
                    snap.Humans,
                    snap.MaxHumans,
                    snap.Phase,
                    snap.Wave,
                    snap.ProtocolVersion,
                    snap.HasPassword,
                    snap.ServerPeerId,
                    snap.PingPort);

                using var resp = await _http.PostAsJsonAsync($"{_baseUrl}/api/v1/servers/heartbeat", body, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Conflict || resp.StatusCode == HttpStatusCode.NotFound)
                {
                    lock (_leaseGate)
                    {
                        _serverId = null;
                        _leaseToken = null;
                    }
                    LastError = $"Directory returned {(int)resp.StatusCode}; resetting lease.";
                    return;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    LastError = $"Directory heartbeat HTTP {(int)resp.StatusCode}";
                    return;
                }

                var ack = await resp.Content.ReadFromJsonAsync<HeartbeatAck>(JsonOptions, ct).ConfigureAwait(false);
                if (ack is not null && ack.ServerId != Guid.Empty && !string.IsNullOrEmpty(ack.LeaseToken))
                {
                    lock (_leaseGate)
                    {
                        _serverId = ack.ServerId;
                        _leaseToken = ack.LeaseToken;
                    }
                    LastError = null;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        private (Guid? ServerId, string? LeaseToken) ReadLeaseSnapshot()
        {
            lock (_leaseGate)
            {
                return (_serverId, _leaseToken);
            }
        }

        private async Task SendDeleteOnceAsync(Guid serverId, string leaseToken)
        {
            try
            {
                using var deleteCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_baseUrl}/api/v1/servers/{serverId}");
                req.Headers.TryAddWithoutValidation("X-Lease-Token", leaseToken);
                using var _ = await _http.SendAsync(req, deleteCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private void DisposeResources()
        {
            _cts.Dispose();
            _wakeSignal.Dispose();
            if (_ownsHttp)
            {
                _http.Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _cts.Cancel();
            try
            {
                _loopTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            var (serverId, leaseToken) = ReadLeaseSnapshot();
            if (serverId is { } sid && !string.IsNullOrEmpty(leaseToken))
            {
                SendDeleteOnceAsync(sid, leaseToken).GetAwaiter().GetResult();
            }

            DisposeResources();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _cts.Cancel();
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }

            var (serverId, leaseToken) = ReadLeaseSnapshot();
            if (serverId is { } sid && !string.IsNullOrEmpty(leaseToken))
            {
                await SendDeleteOnceAsync(sid, leaseToken).ConfigureAwait(false);
            }

            DisposeResources();
        }
    }
}
