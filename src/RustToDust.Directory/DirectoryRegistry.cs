using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RustToDust.DirectoryService
{
    public sealed class DirectoryRegistryOptions
    {
        public TimeSpan EntryTtl { get; set; } = TimeSpan.FromSeconds(25);
        public TimeSpan ReaperInterval { get; set; } = TimeSpan.FromSeconds(5);
        public int MaxEntries { get; set; } = 256;
        public int MaxEntriesPerIp { get; set; } = 8;
        public int HeartbeatLimitPerMinute { get; set; } = 120;
        public int ListLimitPerMinute { get; set; } = 60;
        public Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    }

    public enum DirectoryOpStatus
    {
        Ok = 200,
        NoContent = 204,
        BadRequest = 400,
        Forbidden = 403,
        NotFound = 404,
        Conflict = 409,
        TooManyRequests = 429,
        ServiceUnavailable = 503
    }

    public readonly record struct DirectoryOpResult<T>(DirectoryOpStatus Status, T? Value, string? Error = null);

    public sealed class DirectoryRegistry
    {
        private sealed class RegistryEntry
        {
            public Guid ServerId;
            public string LeaseToken = string.Empty;
            public byte[] LeaseTokenBytes = Array.Empty<byte>();
            public string OwnerIp = string.Empty;
            public string Name = string.Empty;
            public string PublicHost = string.Empty;
            public int UdpPort;
            public string Map = string.Empty;
            public int Seed;
            public int Humans;
            public int MaxHumans;
            public string Phase = string.Empty;
            public int Wave;
            public int ProtocolVersion;
            public bool HasPassword;
            public string? ServerPeerId;
            public int PingPort;
            public DateTimeOffset ExpiresAtUtc;
        }

        private sealed class RateWindow
        {
            public long MinuteBucket;
            public int Count;
        }

        private readonly object _gate = new();
        private readonly Dictionary<Guid, RegistryEntry> _entries = new();
        private readonly Dictionary<string, RateWindow> _heartbeatRates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RateWindow> _listRates = new(StringComparer.Ordinal);
        private readonly DirectoryRegistryOptions _options;

        public DirectoryRegistry(DirectoryRegistryOptions? options = null)
        {
            _options = options ?? new DirectoryRegistryOptions();
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    PurgeExpiredLocked(_options.UtcNow());
                    return _entries.Count;
                }
            }
        }

        public DirectoryOpResult<DirectoryHeartbeatResponse> UpsertHeartbeat(DirectoryHeartbeatRequest req, IPAddress callerIp)
        {
            if (req is null)
            {
                return new(DirectoryOpStatus.BadRequest, null, "Request body required.");
            }

            IPAddress normalizedCaller = NormalizeIp(callerIp);
            string callerKey = normalizedCaller.ToString();
            DateTimeOffset now = _options.UtcNow();

            lock (_gate)
            {
                PurgeExpiredLocked(now);

                if (!AllowRateLocked(_heartbeatRates, callerKey, now, _options.HeartbeatLimitPerMinute))
                {
                    return new(DirectoryOpStatus.TooManyRequests, null, "Heartbeat rate limit exceeded.");
                }

                if (req.UdpPort < 1 || req.UdpPort > 65535)
                {
                    return new(DirectoryOpStatus.BadRequest, null, "udpPort must be in 1..65535.");
                }
                if (req.PingPort < 0 || req.PingPort > 65535)
                {
                    return new(DirectoryOpStatus.BadRequest, null, "pingPort must be in 0..65535.");
                }

                int protocolVersion = Math.Max(1, req.ProtocolVersion);
                if (!TryNormalizeServerPeerId(req.ServerPeerId, out string? normalizedPeerId))
                {
                    return new(DirectoryOpStatus.BadRequest, null, "serverPeerId must be 64 hexadecimal characters.");
                }
                if (protocolVersion >= 10 && normalizedPeerId is null)
                {
                    return new(DirectoryOpStatus.BadRequest, null, "serverPeerId is required for protocolVersion >= 10.");
                }

                string resolvedHost;
                if (string.IsNullOrWhiteSpace(req.PublicHost) ||
                    string.Equals(req.PublicHost.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
                {
                    resolvedHost = callerKey;
                }
                else
                {
                    resolvedHost = req.PublicHost.Trim();
                    if (resolvedHost.Length > 253 || ContainsWhitespaceOrControl(resolvedHost))
                    {
                        return new(DirectoryOpStatus.BadRequest, null, "Invalid publicHost.");
                    }

                    if (!IPAddress.IsLoopback(normalizedCaller) && IsLoopbackOrWildcardHost(resolvedHost))
                    {
                        return new(DirectoryOpStatus.BadRequest, null, "Non-loopback callers cannot advertise a loopback or wildcard publicHost.");
                    }
                }

                string cleanName = SanitizeLabel(req.Name, "Rust to Dust", 48);
                string cleanMap = SanitizeLabel(req.Map, "desert", 24).ToLowerInvariant();
                string cleanPhase = SanitizeLabel(req.Phase, "Active", 16);
                int maxHumans = Math.Clamp(req.MaxHumans, 1, 12);
                int humans = Math.Clamp(req.Humans, 0, maxHumans);
                int wave = Math.Max(0, req.Wave);

                if (req.ServerId is { } serverId && serverId != Guid.Empty)
                {
                    if (!_entries.TryGetValue(serverId, out var existing))
                    {
                        return new(DirectoryOpStatus.Conflict, null, "Unknown or expired serverId.");
                    }

                    if (!VerifyLeaseToken(existing, req.LeaseToken))
                    {
                        return new(DirectoryOpStatus.Forbidden, null, "Invalid leaseToken.");
                    }

                    existing.Name = cleanName;
                    existing.PublicHost = resolvedHost;
                    existing.UdpPort = req.UdpPort;
                    existing.Map = cleanMap;
                    existing.Seed = req.Seed;
                    existing.Humans = humans;
                    existing.MaxHumans = maxHumans;
                    existing.Phase = cleanPhase;
                    existing.Wave = wave;
                    existing.ProtocolVersion = protocolVersion;
                    existing.HasPassword = req.HasPassword;
                    existing.ServerPeerId = normalizedPeerId;
                    existing.PingPort = req.PingPort;
                    existing.ExpiresAtUtc = now + _options.EntryTtl;

                    return new(DirectoryOpStatus.Ok, new DirectoryHeartbeatResponse
                    {
                        ServerId = existing.ServerId,
                        LeaseToken = existing.LeaseToken,
                        TtlSeconds = Math.Max(1, (int)Math.Ceiling(_options.EntryTtl.TotalSeconds))
                    });
                }

                if (_entries.Count >= _options.MaxEntries)
                {
                    return new(DirectoryOpStatus.ServiceUnavailable, null, "Directory capacity reached.");
                }

                int ipCount = 0;
                foreach (var entry in _entries.Values)
                {
                    if (string.Equals(entry.OwnerIp, callerKey, StringComparison.Ordinal))
                    {
                        ipCount++;
                    }
                }
                if (ipCount >= _options.MaxEntriesPerIp)
                {
                    return new(DirectoryOpStatus.TooManyRequests, null, "Per-IP server registration limit reached.");
                }

                Guid newId = Guid.NewGuid();
                string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
                var created = new RegistryEntry
                {
                    ServerId = newId,
                    LeaseToken = token,
                    LeaseTokenBytes = Encoding.UTF8.GetBytes(token),
                    OwnerIp = callerKey,
                    Name = cleanName,
                    PublicHost = resolvedHost,
                    UdpPort = req.UdpPort,
                    Map = cleanMap,
                    Seed = req.Seed,
                    Humans = humans,
                    MaxHumans = maxHumans,
                    Phase = cleanPhase,
                    Wave = wave,
                    ProtocolVersion = protocolVersion,
                    HasPassword = req.HasPassword,
                    ServerPeerId = normalizedPeerId,
                    PingPort = req.PingPort,
                    ExpiresAtUtc = now + _options.EntryTtl
                };
                _entries[newId] = created;

                return new(DirectoryOpStatus.Ok, new DirectoryHeartbeatResponse
                {
                    ServerId = created.ServerId,
                    LeaseToken = created.LeaseToken,
                    TtlSeconds = Math.Max(1, (int)Math.Ceiling(_options.EntryTtl.TotalSeconds))
                });
            }
        }

        public DirectoryOpResult<object> DeleteServer(Guid serverId, string? leaseToken)
        {
            if (serverId == Guid.Empty)
            {
                return new(DirectoryOpStatus.BadRequest, null, "Invalid serverId.");
            }

            DateTimeOffset now = _options.UtcNow();
            lock (_gate)
            {
                PurgeExpiredLocked(now);

                if (!_entries.TryGetValue(serverId, out var existing))
                {
                    return new(DirectoryOpStatus.NotFound, null, "Server not found.");
                }

                if (!VerifyLeaseToken(existing, leaseToken))
                {
                    return new(DirectoryOpStatus.Forbidden, null, "Invalid leaseToken.");
                }

                _entries.Remove(serverId);
                return new(DirectoryOpStatus.NoContent, null);
            }
        }

        public DirectoryOpResult<IReadOnlyList<DirectoryServerView>> ListServers(IPAddress callerIp)
        {
            string callerKey = NormalizeIp(callerIp).ToString();
            DateTimeOffset now = _options.UtcNow();

            lock (_gate)
            {
                PurgeExpiredLocked(now);

                if (!AllowRateLocked(_listRates, callerKey, now, _options.ListLimitPerMinute))
                {
                    return new(DirectoryOpStatus.TooManyRequests, null, "List rate limit exceeded.");
                }

                var list = new List<DirectoryServerView>(_entries.Count);
                foreach (var entry in _entries.Values)
                {
                    list.Add(new DirectoryServerView
                    {
                        ServerId = entry.ServerId,
                        Name = entry.Name,
                        PublicHost = entry.PublicHost,
                        UdpPort = entry.UdpPort,
                        Map = entry.Map,
                        Seed = entry.Seed,
                        Humans = entry.Humans,
                        MaxHumans = entry.MaxHumans,
                        Phase = entry.Phase,
                        Wave = entry.Wave,
                        ProtocolVersion = entry.ProtocolVersion,
                        HasPassword = entry.HasPassword,
                        ServerPeerId = entry.ServerPeerId,
                        PingPort = entry.PingPort,
                        ExpiresAtUtc = entry.ExpiresAtUtc
                    });
                }

                list.Sort((a, b) =>
                {
                    int cmp = b.Humans.CompareTo(a.Humans);
                    return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });

                return new(DirectoryOpStatus.Ok, list);
            }
        }

        public int SweepExpired()
        {
            DateTimeOffset now = _options.UtcNow();
            lock (_gate)
            {
                return PurgeExpiredLocked(now);
            }
        }

        private int PurgeExpiredLocked(DateTimeOffset now)
        {
            List<Guid>? expired = null;
            foreach (var kv in _entries)
            {
                if (kv.Value.ExpiresAtUtc <= now)
                {
                    expired ??= new List<Guid>();
                    expired.Add(kv.Key);
                }
            }
            if (expired is not null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    _entries.Remove(expired[i]);
                }
            }

            long currentBucket = now.ToUnixTimeSeconds() / 60;
            PruneRateBucketsLocked(_heartbeatRates, currentBucket);
            PruneRateBucketsLocked(_listRates, currentBucket);

            return expired?.Count ?? 0;
        }

        private static void PruneRateBucketsLocked(Dictionary<string, RateWindow> buckets, long currentBucket)
        {
            if (buckets.Count == 0) return;
            List<string>? stale = null;
            foreach (var kv in buckets)
            {
                if (kv.Value.MinuteBucket < currentBucket)
                {
                    stale ??= new List<string>();
                    stale.Add(kv.Key);
                }
            }
            if (stale is not null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    buckets.Remove(stale[i]);
                }
            }
        }

        private static bool AllowRateLocked(Dictionary<string, RateWindow> buckets, string key, DateTimeOffset now, int limit)
        {
            if (limit <= 0) return true;
            long bucket = now.ToUnixTimeSeconds() / 60;
            if (!buckets.TryGetValue(key, out var win) || win.MinuteBucket != bucket)
            {
                win = new RateWindow { MinuteBucket = bucket, Count = 0 };
                buckets[key] = win;
            }
            win.Count++;
            return win.Count <= limit;
        }

        private static bool VerifyLeaseToken(RegistryEntry entry, string? suppliedToken)
        {
            if (string.IsNullOrEmpty(suppliedToken)) return false;
            byte[] suppliedBytes = Encoding.UTF8.GetBytes(suppliedToken);
            return suppliedBytes.Length == entry.LeaseTokenBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(entry.LeaseTokenBytes, suppliedBytes);
        }

        private static IPAddress NormalizeIp(IPAddress ip) =>
            ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        private static bool IsLoopbackOrWildcardHost(string host)
        {
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IPAddress.TryParse(host, out var ip))
            {
                ip = NormalizeIp(ip);
                return IPAddress.IsLoopback(ip) ||
                       ip.Equals(IPAddress.Any) ||
                       ip.Equals(IPAddress.IPv6Any);
            }

            return false;
        }

        private static bool ContainsWhitespaceOrControl(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryNormalizeServerPeerId(string? raw, out string? normalized)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                normalized = null;
                return true;
            }
            string trimmed = raw.Trim();
            if (trimmed.Length != 64)
            {
                normalized = null;
                return false;
            }
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    normalized = null;
                    return false;
                }
            }
            normalized = trimmed.ToLowerInvariant();
            return true;
        }

        private static string SanitizeLabel(string? raw, string fallback, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            string trimmed = raw.Trim();
            for (int i = 0; i < trimmed.Length && sb.Length < maxLen; i++)
            {
                char ch = trimmed[i];
                if (!char.IsControl(ch))
                {
                    sb.Append(ch);
                }
            }
            return sb.Length == 0 ? fallback : sb.ToString();
        }
    }
}
