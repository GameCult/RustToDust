using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RustToDust.Net
{
    public sealed record ServerPingResult(
        string Host,
        int Port,
        IPEndPoint? ResolvedEndPoint,
        bool Success,
        int RttMs,
        ServerPingSummary? Summary);

    public static class ServerPingProbe
    {
        public static async Task<ServerPingResult> ProbeAsync(
            string host,
            int port,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
            {
                return new ServerPingResult(host ?? string.Empty, port, null, false, -1, null);
            }

            IPAddress? resolvedIp = null;
            if (IPAddress.TryParse(host.Trim(), out var parsed))
            {
                resolvedIp = parsed;
            }
            else
            {
                try
                {
                    var addrs = await Dns.GetHostAddressesAsync(host.Trim(), ct).ConfigureAwait(false);
                    for (int i = 0; i < addrs.Length; i++)
                    {
                        if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                        {
                            resolvedIp = addrs[i];
                            break;
                        }
                    }
                    if (resolvedIp is null && addrs.Length > 0)
                    {
                        resolvedIp = addrs[0];
                    }
                }
                catch
                {
                    return new ServerPingResult(host, port, null, false, -1, null);
                }
            }

            if (resolvedIp is null)
            {
                return new ServerPingResult(host, port, null, false, -1, null);
            }

            var ep = new IPEndPoint(resolvedIp, port);
            var res = await ProbeAsync(ep, timeout, ct).ConfigureAwait(false);
            return res with { Host = host };
        }

        public static async Task<ServerPingResult> ProbeAsync(
            IPEndPoint target,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            using var socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(
                target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
                0));

            ulong nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8), 0);
            byte[] ping = SnapshotCodec.EncodePing(nonce);
            byte[] recvBuf = new byte[512];

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                long startTs = Stopwatch.GetTimestamp();
                await socket.SendToAsync(ping, SocketFlags.None, target, timeoutCts.Token).ConfigureAwait(false);

                EndPoint anyRemote = target.AddressFamily == AddressFamily.InterNetworkV6
                    ? new IPEndPoint(IPAddress.IPv6Any, 0)
                    : new IPEndPoint(IPAddress.Any, 0);

                while (!timeoutCts.IsCancellationRequested)
                {
                    var res = await socket.ReceiveFromAsync(recvBuf, SocketFlags.None, anyRemote, timeoutCts.Token).ConfigureAwait(false);
                    if (SnapshotCodec.TryDecodePong(recvBuf.AsSpan(0, res.ReceivedBytes), out var summary) &&
                        summary.ClientNonce == nonce)
                    {
                        int rttMs = Math.Max(1, (int)Math.Round(Stopwatch.GetElapsedTime(startTs).TotalMilliseconds));
                        return new ServerPingResult(target.Address.ToString(), target.Port, target, true, rttMs, summary);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }

            return new ServerPingResult(target.Address.ToString(), target.Port, target, false, -1, null);
        }

        public static async Task<ServerPingResult[]> ProbeManyAsync(
            IReadOnlyList<(string Host, int Port)> targets,
            TimeSpan timeout,
            int maxConcurrency = 16,
            CancellationToken ct = default)
        {
            var results = new ServerPingResult[targets.Count];
            using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
            var tasks = new Task[targets.Count];

            for (int i = 0; i < targets.Count; i++)
            {
                int idx = i;
                var target = targets[i];
                tasks[i] = Task.Run(async () =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        results[idx] = await ProbeAsync(target.Host, target.Port, timeout, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results;
        }
    }
}
