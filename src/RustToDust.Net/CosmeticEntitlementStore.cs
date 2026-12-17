using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustToDust.Net
{
    public sealed record CosmeticAuthCredentials(
        byte[] DevicePrivateKeySeed,
        byte[] DevicePublicKey,
        byte[]? RawTokenBytes)
    {
        public string? AccountName { get; init; }
        public long? BalanceCultCoin { get; init; }
        public long? LastRefreshedUnix { get; init; }

        public CosmeticAuthCredentials(
            byte[] devicePrivateKeySeed,
            byte[] devicePublicKey,
            byte[]? rawTokenBytes,
            string? accountName,
            long? balanceCultCoin,
            long? lastRefreshedUnix = null)
            : this(devicePrivateKeySeed, devicePublicKey, rawTokenBytes)
        {
            AccountName = accountName;
            BalanceCultCoin = balanceCultCoin;
            LastRefreshedUnix = lastRefreshedUnix;
        }

        public bool HasToken =>
            RawTokenBytes is { Length: > 0 } &&
            DevicePrivateKeySeed is { Length: CosmeticEntitlementVerifier.PrivateKeySeedLength } &&
            DevicePublicKey is { Length: CosmeticEntitlementVerifier.PublicKeyLength };
    }

    internal sealed record CosmeticAuthStoreData
    {
        [JsonPropertyName("version")]
        public int Version { get; init; } = 1;

        [JsonPropertyName("devicePrivateKeySeedBase64")]
        public string DevicePrivateKeySeedBase64 { get; init; } = string.Empty;

        [JsonPropertyName("tokenBase64")]
        public string? TokenBase64 { get; init; }

        [JsonPropertyName("accountName")]
        public string? AccountName { get; init; }

        [JsonPropertyName("balanceCultCoin")]
        public long? BalanceCultCoin { get; init; }

        [JsonPropertyName("lastRefreshedUnix")]
        public long? LastRefreshedUnix { get; init; }
    }

    /// <summary>
    /// Dedicated local credential store (<c>user://cosmetic_auth.json</c>) separated from <c>game_settings.json</c>
    /// so settings backups never leak the device Ed25519 private key seed or signed entitlement token.
    /// </summary>
    public sealed class CosmeticEntitlementStore
    {
        public const string DefaultFileName = "cosmetic_auth.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _gate = new();
        private readonly string? _storagePath;
        private CosmeticAuthCredentials? _cached;

        public CosmeticEntitlementStore(string? storagePath = null)
        {
            _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        }

        public string? StoragePath => _storagePath;

        public CosmeticAuthCredentials LoadCredentials(bool createIfMissing = true)
        {
            lock (_gate)
            {
                return CloneCredentials(LoadCredentialsLocked(createIfMissing));
            }
        }

        private CosmeticAuthCredentials LoadCredentialsLocked(bool createIfMissing)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            if (_storagePath is not null && File.Exists(_storagePath))
            {
                try
                {
                    string json = File.ReadAllText(_storagePath);
                    CosmeticAuthStoreData? data = JsonSerializer.Deserialize<CosmeticAuthStoreData>(json, JsonOptions);
                    if (data is not null && !string.IsNullOrWhiteSpace(data.DevicePrivateKeySeedBase64))
                    {
                        byte[] seed = Convert.FromBase64String(data.DevicePrivateKeySeedBase64.Trim());
                        if (seed.Length == CosmeticEntitlementVerifier.PrivateKeySeedLength)
                        {
                            byte[] pub = CosmeticEntitlementVerifier.DeriveEd25519PublicKey(seed);
                            byte[]? tokenBytes = TryDecodeOptionalBase64(data.TokenBase64);
                            string? accountName = tokenBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(data.AccountName)
                                ? data.AccountName.Trim()
                                : null;
                            long? balance = tokenBytes is { Length: > 0 } ? data.BalanceCultCoin : null;
                            long? refreshed = tokenBytes is { Length: > 0 } ? data.LastRefreshedUnix : null;
                            _cached = new CosmeticAuthCredentials(seed, pub, tokenBytes, accountName, balance, refreshed);
                            return _cached;
                        }
                    }
                }
                catch
                {
                    // Corrupted or unreadable auth file falls through to regenerate a clean device keypair.
                }
            }

            (byte[] freshSeed, byte[] freshPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
            _cached = new CosmeticAuthCredentials(freshSeed, freshPub, null);
            if (createIfMissing && _storagePath is not null)
            {
                PersistLocked(_cached);
            }
            return _cached;
        }

        public void SaveToken(byte[]? rawTokenBytes) =>
            SaveEntitlementSession(rawTokenBytes, accountName: null, balanceCultCoin: null, lastRefreshedUnix: null);

        public void SaveEntitlementSession(
            byte[]? rawTokenBytes,
            string? accountName,
            long? balanceCultCoin,
            long? lastRefreshedUnix = null)
        {
            lock (_gate)
            {
                CosmeticAuthCredentials current = LoadCredentialsLocked(createIfMissing: false);
                byte[]? tokenCopy = rawTokenBytes is { Length: > 0 } ? (byte[])rawTokenBytes.Clone() : null;
                string? safeAccount = tokenCopy is not null && !string.IsNullOrWhiteSpace(accountName)
                    ? accountName.Trim()
                    : null;
                long? safeBalance = tokenCopy is not null ? balanceCultCoin : null;
                long? safeRefreshed = tokenCopy is not null ? lastRefreshedUnix : null;

                _cached = new CosmeticAuthCredentials(
                    (byte[])current.DevicePrivateKeySeed.Clone(),
                    (byte[])current.DevicePublicKey.Clone(),
                    tokenCopy,
                    safeAccount,
                    safeBalance,
                    safeRefreshed);
                if (_storagePath is not null)
                {
                    PersistLocked(_cached);
                }
            }
        }

        public void ClearToken() => SaveEntitlementSession(null, null, null, null);

        private void PersistLocked(CosmeticAuthCredentials creds)
        {
            if (_storagePath is null) return;
            try
            {
                string? dir = Path.GetDirectoryName(_storagePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var data = new CosmeticAuthStoreData
                {
                    Version = 1,
                    DevicePrivateKeySeedBase64 = Convert.ToBase64String(creds.DevicePrivateKeySeed),
                    TokenBase64 = creds.RawTokenBytes is { Length: > 0 }
                        ? Convert.ToBase64String(creds.RawTokenBytes)
                        : null,
                    AccountName = creds.AccountName,
                    BalanceCultCoin = creds.BalanceCultCoin,
                    LastRefreshedUnix = creds.LastRefreshedUnix
                };

                string json = JsonSerializer.Serialize(data, JsonOptions);
                string tmpPath = _storagePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, _storagePath, overwrite: true);
            }
            catch
            {
                // Best-effort persistence: never crash gameplay if user directory is read-only.
            }
        }

        private static byte[]? TryDecodeOptionalBase64(string? b64)
        {
            if (string.IsNullOrWhiteSpace(b64))
            {
                return null;
            }
            try
            {
                byte[] decoded = Convert.FromBase64String(b64.Trim());
                return decoded.Length > 0 ? decoded : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static CosmeticAuthCredentials CloneCredentials(CosmeticAuthCredentials src) =>
            new(
                (byte[])src.DevicePrivateKeySeed.Clone(),
                (byte[])src.DevicePublicKey.Clone(),
                src.RawTokenBytes is { Length: > 0 } ? (byte[])src.RawTokenBytes.Clone() : null,
                src.AccountName,
                src.BalanceCultCoin,
                src.LastRefreshedUnix);
    }
}
