using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameCult.Networking.Quic;

namespace RustToDust.Net
{
    internal sealed class KnownHostsFileData
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("hosts")]
        public Dictionary<string, string> Hosts { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Silent-TOFU pin store (<c>user://known_hosts.json</c>) mapping canonical <c>host:port</c>
    /// endpoints to verified 64-hex <see cref="QuicPeerId"/> values.
    /// <see cref="TryTrustFirstUse"/> NEVER overwrites an existing saved key.
    /// </summary>
    public sealed class KnownHostsStore
    {
        public const string DefaultFileName = "known_hosts.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _gate = new();
        private readonly string? _storagePath;
        private readonly Dictionary<string, string> _hosts = new(StringComparer.Ordinal);

        public KnownHostsStore(string? storagePath = null)
        {
            _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : Path.GetFullPath(storagePath);
            LoadFromDisk();
        }

        public string? StoragePath => _storagePath;

        public static string CanonicalKey(IPEndPoint endPoint)
        {
            if (endPoint is null) throw new ArgumentNullException(nameof(endPoint));
            IPAddress addr = endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address;
            return CanonicalKey(addr.ToString(), endPoint.Port);
        }

        public static string CanonicalKey(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                throw new ArgumentException("Host cannot be empty.", nameof(host));
            }
            if (port is < 1 or > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be in 1..65535.");
            }

            string clean = host.Trim();
            if (clean.StartsWith('[') && clean.EndsWith(']') && clean.Length >= 2)
            {
                clean = clean[1..^1];
            }

            if (IPAddress.TryParse(clean, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6)
                {
                    ip = ip.MapToIPv4();
                }
                string ipStr = ip.ToString();
                return ip.AddressFamily == AddressFamily.InterNetworkV6
                    ? $"[{ipStr}]:{port.ToString(CultureInfo.InvariantCulture)}"
                    : $"{ipStr}:{port.ToString(CultureInfo.InvariantCulture)}";
            }

            string normHost = clean.ToLowerInvariant();
            return $"{normHost}:{port.ToString(CultureInfo.InvariantCulture)}";
        }

        public bool TryGetPinnedPeer(string hostKey, out QuicPeerId peerId)
        {
            peerId = default;
            if (string.IsNullOrWhiteSpace(hostKey))
            {
                return false;
            }

            string key = NormalizeLookupKey(hostKey);
            lock (_gate)
            {
                if (_hosts.TryGetValue(key, out string? hex) && QuicPeerId.TryParse(hex, out peerId))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Records <paramref name="peerId"/> on first use if <paramref name="hostKey"/> has no existing pin.
        /// Never overwrites an already-pinned key.
        /// </summary>
        public bool TryTrustFirstUse(string hostKey, QuicPeerId peerId)
        {
            if (string.IsNullOrWhiteSpace(hostKey) || !peerId.IsValid)
            {
                return false;
            }

            string key = NormalizeLookupKey(hostKey);
            string hex = peerId.ToHex();
            lock (_gate)
            {
                if (_hosts.ContainsKey(key))
                {
                    return false;
                }
                _hosts[key] = hex;
                PersistLocked();
                return true;
            }
        }

        public void ReplacePinnedPeer(string hostKey, QuicPeerId peerId)
        {
            if (string.IsNullOrWhiteSpace(hostKey))
            {
                throw new ArgumentException("Host key cannot be empty.", nameof(hostKey));
            }
            if (!peerId.IsValid)
            {
                throw new ArgumentException("PeerId must be valid.", nameof(peerId));
            }

            string key = NormalizeLookupKey(hostKey);
            lock (_gate)
            {
                _hosts[key] = peerId.ToHex();
                PersistLocked();
            }
        }

        public bool ForgetPeer(string hostKey)
        {
            if (string.IsNullOrWhiteSpace(hostKey))
            {
                return false;
            }

            string key = NormalizeLookupKey(hostKey);
            lock (_gate)
            {
                bool removed = _hosts.Remove(key);
                if (removed)
                {
                    PersistLocked();
                }
                return removed;
            }
        }

        private static string NormalizeLookupKey(string hostKey) => hostKey.Trim().ToLowerInvariant();

        private void LoadFromDisk()
        {
            if (_storagePath is null || !File.Exists(_storagePath))
            {
                return;
            }

            try
            {
                string json = File.ReadAllText(_storagePath);
                KnownHostsFileData? data = JsonSerializer.Deserialize<KnownHostsFileData>(json, JsonOptions);
                if (data?.Hosts is null)
                {
                    return;
                }
                lock (_gate)
                {
                    foreach (var kv in data.Hosts)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && QuicPeerId.TryParse(kv.Value, out var parsed))
                        {
                            _hosts[NormalizeLookupKey(kv.Key)] = parsed.ToHex();
                        }
                    }
                }
            }
            catch
            {
                // Corrupt known_hosts file falls back to empty rather than crashing startup.
            }
        }

        private void PersistLocked()
        {
            if (_storagePath is null)
            {
                return;
            }

            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var data = new KnownHostsFileData
            {
                Version = 1,
                Hosts = new Dictionary<string, string>(_hosts, StringComparer.Ordinal)
            };
            string json = JsonSerializer.Serialize(data, JsonOptions);
            string tmpPath = $"{_storagePath}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, _storagePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
    }
}
