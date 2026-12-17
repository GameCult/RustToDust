using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RustToDust.Core;

namespace RustToDust.Net
{
    public sealed record BifrostWellKnownKeys(
        string ActiveKeyId,
        IReadOnlyDictionary<string, byte[]> PublicKeysByKeyId);

    public sealed record BifrostCatalogItem(
        ushort ShortId,
        string SkuId,
        string DisplayName,
        string Category,
        string Slot,
        long PriceCoins,
        long EurCents,
        long UsdCentsApprox);

    public sealed record BifrostCatalogSnapshot(
        string SettlementCurrency,
        int CoinsPerEur,
        double EurToUsdDisplayRate,
        IReadOnlyDictionary<ushort, BifrostCatalogItem> ByShortId,
        IReadOnlyDictionary<string, BifrostCatalogItem> BySkuId);

    public sealed record BifrostDeviceClaimResponse(
        Guid ClaimId,
        string UserCode,
        string VerificationUrl,
        long ExpiresAtUnix,
        int PollIntervalSeconds);

    public sealed record BifrostRefreshChallengeResponse(
        string Challenge,
        long ExpiresAtUnix);

    public sealed record BifrostIssuedTokenResponse(
        byte[] TokenBytes,
        long ExpiresAtUnix,
        long BalanceCultCoin,
        string AccountName);

    public sealed record BifrostActiveClaim(
        Guid ClaimId,
        string UserCode,
        string VerificationUrl,
        long ExpiresAtUnix,
        int PollIntervalSeconds);

    public readonly record struct BifrostHttpResult<T>(
        bool IsSuccess,
        T? Value,
        int StatusCode,
        string? ErrorCode,
        string? ErrorMessage,
        TimeSpan? RetryAfter,
        bool IsNetworkError)
    {
        public static BifrostHttpResult<T> Ok(T value, int statusCode = 200) =>
            new(true, value, statusCode, null, null, null, false);

        public static BifrostHttpResult<T> Fail(
            int statusCode,
            string? errorCode,
            string? errorMessage,
            TimeSpan? retryAfter = null,
            bool isNetworkError = false) =>
            new(false, default, statusCode, errorCode, errorMessage, retryAfter, isNetworkError);

        public string DisplayError =>
            !string.IsNullOrWhiteSpace(ErrorMessage) ? ErrorMessage! :
            !string.IsNullOrWhiteSpace(ErrorCode) ? ErrorCode! :
            IsNetworkError ? "Network request failed." :
            $"HTTP {StatusCode}";
    }

    public sealed record CosmeticEntitlementSnapshot(
        bool IsLinked,
        IReadOnlySet<ushort> VerifiedSkuIds,
        string? AccountName,
        long? BalanceCultCoin,
        long TokenExpiresAtUnix,
        BifrostActiveClaim? ActiveClaim,
        BifrostCatalogSnapshot? Catalog,
        string StatusMessage,
        bool StatusIsError,
        bool IsBusy,
        bool NetworkEnabled,
        string BifrostBaseUrl,
        int Version)
    {
        public static readonly CosmeticEntitlementSnapshot Empty = new(
            IsLinked: false,
            VerifiedSkuIds: CosmeticEntitlementVerifier.EmptySkuSet,
            AccountName: null,
            BalanceCultCoin: null,
            TokenExpiresAtUnix: 0,
            ActiveClaim: null,
            Catalog: null,
            StatusMessage: string.Empty,
            StatusIsError: false,
            IsBusy: false,
            NetworkEnabled: false,
            BifrostBaseUrl: string.Empty,
            Version: 0);
    }

    /// <summary>
    /// Pure .NET 8 HTTP client and RFC 8032 Ed25519 Proof-of-Possession signer for Bifrost Cut 28c cosmetics endpoints.
    /// </summary>
    public sealed class BifrostCosmeticsClient : IDisposable
    {
        public const string DefaultBaseUrl = "https://bifrost.gamecult.org";
        public const string ClaimVerificationPagePath = "/Cosmetics/Claim";
        public const string ShopPagePath = "/Cosmetics";
        public const double DefaultTimeoutSeconds = 8.0;

        // Distinct domain tags matching Bifrost.Web.Features.Cosmetics.CosmeticTokenService byte-for-byte.
        private static ReadOnlySpan<byte> ClaimPopDomainTag => "rtd.bifrost.claim.v1\0"u8;
        private static ReadOnlySpan<byte> RefreshPopDomainTag => "rtd.bifrost.refresh.v1\0"u8;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly HttpClient? _http;
        private readonly string _baseUrl;
        private readonly Func<DateTimeOffset> _utcNow;
        private bool _disposed;

        public BifrostCosmeticsClient(
            string? baseUrl = null,
            HttpMessageHandler? handler = null,
            TimeSpan? timeout = null,
            Func<DateTimeOffset>? utcNowProvider = null)
        {
            _baseUrl = NormalizeBaseUrl(baseUrl ?? DefaultBaseUrl);
            _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            if (!string.IsNullOrEmpty(_baseUrl))
            {
                _http = handler is not null
                    ? new HttpClient(handler, disposeHandler: false)
                    : new HttpClient();
                _http.Timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds);
                _http.DefaultRequestHeaders.UserAgent.ParseAdd("RustToDust/1.0 (+https://gamecult.org)");
            }
        }

        public string BaseUrl => _baseUrl;

        public static string NormalizeBaseUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string trimmed = raw.Trim();
            if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            trimmed = trimmed.TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            {
                return string.Empty;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return trimmed;
        }

        public static bool IsSameOriginHttpUrl(string? candidateUrl, string? trustedBaseUrl)
        {
            if (string.IsNullOrWhiteSpace(candidateUrl) || string.IsNullOrWhiteSpace(trustedBaseUrl))
            {
                return false;
            }

            if (!Uri.TryCreate(candidateUrl.Trim(), UriKind.Absolute, out Uri? candidate) ||
                !Uri.TryCreate(trustedBaseUrl.Trim(), UriKind.Absolute, out Uri? trusted))
            {
                return false;
            }

            bool isHttp = string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(candidate.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            if (!isHttp)
            {
                return false;
            }

            return string.Equals(candidate.Scheme, trusted.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(candidate.Host, trusted.Host, StringComparison.OrdinalIgnoreCase) &&
                   candidate.Port == trusted.Port;
        }

        /// <summary>
        /// Builds the exact Proof-of-Possession signing payload for exchanging an approved device claim:
        /// <c>"rtd.bifrost.claim.v1\0" || UTF8(claimId.ToString("D")) || devicePubKey32</c>.
        /// </summary>
        public static byte[] BuildClaimPopPayload(Guid claimId, ReadOnlySpan<byte> devicePublicKey32)
        {
            if (devicePublicKey32.Length != CosmeticEntitlementVerifier.PublicKeyLength)
            {
                throw new ArgumentException(
                    $"DevicePublicKey must be {CosmeticEntitlementVerifier.PublicKeyLength} bytes.",
                    nameof(devicePublicKey32));
            }

            byte[] idBytes = Encoding.UTF8.GetBytes(claimId.ToString("D"));
            byte[] payload = new byte[ClaimPopDomainTag.Length + idBytes.Length + devicePublicKey32.Length];
            int offset = 0;
            ClaimPopDomainTag.CopyTo(payload.AsSpan(offset, ClaimPopDomainTag.Length));
            offset += ClaimPopDomainTag.Length;
            idBytes.CopyTo(payload.AsSpan(offset, idBytes.Length));
            offset += idBytes.Length;
            devicePublicKey32.CopyTo(payload.AsSpan(offset, devicePublicKey32.Length));
            return payload;
        }

        /// <summary>
        /// Builds the exact Proof-of-Possession signing payload for silent token refresh:
        /// <c>"rtd.bifrost.refresh.v1\0" || UTF8(challenge) || devicePubKey32</c>.
        /// </summary>
        public static byte[] BuildRefreshPopPayload(string challenge, ReadOnlySpan<byte> devicePublicKey32)
        {
            if (string.IsNullOrEmpty(challenge))
            {
                throw new ArgumentException("Challenge must not be null or empty.", nameof(challenge));
            }
            if (devicePublicKey32.Length != CosmeticEntitlementVerifier.PublicKeyLength)
            {
                throw new ArgumentException(
                    $"DevicePublicKey must be {CosmeticEntitlementVerifier.PublicKeyLength} bytes.",
                    nameof(devicePublicKey32));
            }

            byte[] challengeBytes = Encoding.UTF8.GetBytes(challenge);
            byte[] payload = new byte[RefreshPopDomainTag.Length + challengeBytes.Length + devicePublicKey32.Length];
            int offset = 0;
            RefreshPopDomainTag.CopyTo(payload.AsSpan(offset, RefreshPopDomainTag.Length));
            offset += RefreshPopDomainTag.Length;
            challengeBytes.CopyTo(payload.AsSpan(offset, challengeBytes.Length));
            offset += challengeBytes.Length;
            devicePublicKey32.CopyTo(payload.AsSpan(offset, devicePublicKey32.Length));
            return payload;
        }

        public static byte[] SignPopPayload(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> devicePrivateKeySeed32)
        {
            if (devicePrivateKeySeed32.Length != CosmeticEntitlementVerifier.PrivateKeySeedLength)
            {
                throw new ArgumentException(
                    $"DevicePrivateKeySeed must be {CosmeticEntitlementVerifier.PrivateKeySeedLength} bytes.",
                    nameof(devicePrivateKeySeed32));
            }

            byte[] seed = devicePrivateKeySeed32.ToArray();
            byte[] msg = payload.ToArray();
            byte[] sig = new byte[CosmeticEntitlementVerifier.SignatureLength];
            Ed25519.Sign(seed, 0, msg, 0, msg.Length, sig, 0);
            return sig;
        }

        public static bool TryParseWellKnownKeysJson(string json, out BifrostWellKnownKeys? parsed, out string? error)
        {
            parsed = null;
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Empty well-known keys payload.";
                return false;
            }

            WellKnownKeysDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<WellKnownKeysDto>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                error = $"Malformed well-known keys JSON: {ex.Message}";
                return false;
            }

            if (dto is null || dto.Keys is null || dto.Keys.Count == 0)
            {
                error = "Well-known keys response contained no issuer keys.";
                return false;
            }

            var validKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (int i = 0; i < dto.Keys.Count; i++)
            {
                WellKnownKeyEntryDto entry = dto.Keys[i];
                if (entry is null ||
                    !CosmeticTrustedKeys.IsValidKeyId(entry.KeyId) ||
                    !string.Equals(entry.Algorithm, "Ed25519", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(entry.PublicKeyBase64))
                {
                    continue;
                }

                byte[] decoded;
                try
                {
                    decoded = Convert.FromBase64String(entry.PublicKeyBase64.Trim());
                }
                catch (FormatException)
                {
                    continue;
                }

                if (decoded.Length != CosmeticEntitlementVerifier.PublicKeyLength)
                {
                    continue;
                }

                validKeys[entry.KeyId!] = decoded;
            }

            if (validKeys.Count == 0)
            {
                error = "No valid Ed25519 32-byte issuer keys in well-known response.";
                return false;
            }

            string activeKeyId = dto.ActiveKeyId ?? string.Empty;
            parsed = new BifrostWellKnownKeys(activeKeyId, validKeys);
            return true;
        }

        public static bool TryParseCatalogJson(string json, out BifrostCatalogSnapshot? parsed, out string? error)
        {
            parsed = null;
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Empty catalog payload.";
                return false;
            }

            CatalogDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<CatalogDto>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                error = $"Malformed catalog JSON: {ex.Message}";
                return false;
            }

            if (dto is null || dto.Items is null || dto.Items.Count == 0)
            {
                error = "Catalog response contained no items.";
                return false;
            }

            var byShort = new Dictionary<ushort, BifrostCatalogItem>(dto.Items.Count);
            var bySku = new Dictionary<string, BifrostCatalogItem>(dto.Items.Count, StringComparer.Ordinal);
            for (int i = 0; i < dto.Items.Count; i++)
            {
                CatalogItemDto item = dto.Items[i];
                if (item is null || item.ShortId == 0 || string.IsNullOrWhiteSpace(item.SkuId))
                {
                    continue;
                }

                var entry = new BifrostCatalogItem(
                    item.ShortId,
                    item.SkuId.Trim(),
                    item.DisplayName ?? item.SkuId.Trim(),
                    item.Category ?? string.Empty,
                    item.Slot ?? string.Empty,
                    item.PriceCoins,
                    item.EurCents,
                    item.UsdCentsApprox);
                byShort[entry.ShortId] = entry;
                bySku[entry.SkuId] = entry;
            }

            if (byShort.Count == 0)
            {
                error = "Catalog contained no valid SKU entries.";
                return false;
            }

            parsed = new BifrostCatalogSnapshot(
                string.IsNullOrWhiteSpace(dto.SettlementCurrency) ? "EUR" : dto.SettlementCurrency.Trim(),
                dto.CoinsPerEur > 0 ? dto.CoinsPerEur : 100,
                dto.EurToUsdDisplayRate > 0 ? dto.EurToUsdDisplayRate : 1.08,
                byShort,
                bySku);
            return true;
        }

        public async Task<BifrostHttpResult<BifrostWellKnownKeys>> GetWellKnownKeysAsync(CancellationToken ct = default)
        {
            var raw = await GetStringAsync("/.well-known/rtd-cosmetic-keys", ct).ConfigureAwait(false);
            if (!raw.IsSuccess)
            {
                return BifrostHttpResult<BifrostWellKnownKeys>.Fail(
                    raw.StatusCode, raw.ErrorCode, raw.ErrorMessage, raw.RetryAfter, raw.IsNetworkError);
            }

            return TryParseWellKnownKeysJson(raw.Value!, out BifrostWellKnownKeys? parsed, out string? err) && parsed is not null
                ? BifrostHttpResult<BifrostWellKnownKeys>.Ok(parsed, raw.StatusCode)
                : BifrostHttpResult<BifrostWellKnownKeys>.Fail(raw.StatusCode, "invalid_keys_payload", err);
        }

        public async Task<BifrostHttpResult<BifrostCatalogSnapshot>> GetCatalogAsync(CancellationToken ct = default)
        {
            var raw = await GetStringAsync("/api/cosmetics/catalog", ct).ConfigureAwait(false);
            if (!raw.IsSuccess)
            {
                return BifrostHttpResult<BifrostCatalogSnapshot>.Fail(
                    raw.StatusCode, raw.ErrorCode, raw.ErrorMessage, raw.RetryAfter, raw.IsNetworkError);
            }

            return TryParseCatalogJson(raw.Value!, out BifrostCatalogSnapshot? parsed, out string? err) && parsed is not null
                ? BifrostHttpResult<BifrostCatalogSnapshot>.Ok(parsed, raw.StatusCode)
                : BifrostHttpResult<BifrostCatalogSnapshot>.Fail(raw.StatusCode, "invalid_catalog_payload", err);
        }

        public async Task<BifrostHttpResult<BifrostDeviceClaimResponse>> CreateDeviceClaimAsync(
            byte[] devicePublicKey32,
            CancellationToken ct = default)
        {
            if (devicePublicKey32 is not { Length: CosmeticEntitlementVerifier.PublicKeyLength })
            {
                return BifrostHttpResult<BifrostDeviceClaimResponse>.Fail(0, "invalid_device_key", "DevicePublicKey must be 32 bytes.");
            }

            string bodyJson = JsonSerializer.Serialize(new
            {
                devicePublicKeyBase64 = Convert.ToBase64String(devicePublicKey32)
            }, JsonOptions);

            var raw = await PostJsonAsync("/api/cosmetics/device-claims", bodyJson, ct).ConfigureAwait(false);
            if (!raw.IsSuccess)
            {
                return BifrostHttpResult<BifrostDeviceClaimResponse>.Fail(
                    raw.StatusCode, raw.ErrorCode, raw.ErrorMessage, raw.RetryAfter, raw.IsNetworkError);
            }

            try
            {
                DeviceClaimDto? dto = JsonSerializer.Deserialize<DeviceClaimDto>(raw.Value!, JsonOptions);
                if (dto is null || dto.ClaimId == Guid.Empty || string.IsNullOrWhiteSpace(dto.UserCode) || string.IsNullOrWhiteSpace(dto.VerificationUrl))
                {
                    return BifrostHttpResult<BifrostDeviceClaimResponse>.Fail(raw.StatusCode, "invalid_claim_response", "Malformed device-claim response.");
                }

                return BifrostHttpResult<BifrostDeviceClaimResponse>.Ok(
                    new BifrostDeviceClaimResponse(
                        dto.ClaimId,
                        dto.UserCode.Trim(),
                        dto.VerificationUrl.Trim(),
                        dto.ExpiresAtUnix,
                        Math.Max(1, dto.PollIntervalSeconds)),
                    raw.StatusCode);
            }
            catch (JsonException ex)
            {
                return BifrostHttpResult<BifrostDeviceClaimResponse>.Fail(raw.StatusCode, "invalid_claim_response", ex.Message);
            }
        }

        public async Task<BifrostHttpResult<BifrostIssuedTokenResponse>> ExchangeDeviceClaimTokenAsync(
            Guid claimId,
            byte[] devicePublicKey32,
            byte[] devicePrivateKeySeed32,
            CancellationToken ct = default)
        {
            if (claimId == Guid.Empty)
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(0, "invalid_claim_id", "ClaimId must not be empty.");
            }
            if (devicePublicKey32 is not { Length: CosmeticEntitlementVerifier.PublicKeyLength } ||
                devicePrivateKeySeed32 is not { Length: CosmeticEntitlementVerifier.PrivateKeySeedLength })
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(0, "invalid_device_key", "Device keypair must be 32 bytes.");
            }

            byte[] payload = BuildClaimPopPayload(claimId, devicePublicKey32);
            byte[] popSig = SignPopPayload(payload, devicePrivateKeySeed32);
            string bodyJson = JsonSerializer.Serialize(new
            {
                devicePublicKeyBase64 = Convert.ToBase64String(devicePublicKey32),
                popSignatureBase64 = Convert.ToBase64String(popSig)
            }, JsonOptions);

            var raw = await PostJsonAsync($"/api/cosmetics/device-claims/{claimId:D}/token", bodyJson, ct).ConfigureAwait(false);
            return ParseIssuedTokenResponse(raw);
        }

        public async Task<BifrostHttpResult<BifrostRefreshChallengeResponse>> RequestRefreshChallengeAsync(
            byte[] devicePublicKey32,
            CancellationToken ct = default)
        {
            if (devicePublicKey32 is not { Length: CosmeticEntitlementVerifier.PublicKeyLength })
            {
                return BifrostHttpResult<BifrostRefreshChallengeResponse>.Fail(0, "invalid_device_key", "DevicePublicKey must be 32 bytes.");
            }

            string bodyJson = JsonSerializer.Serialize(new
            {
                devicePublicKeyBase64 = Convert.ToBase64String(devicePublicKey32)
            }, JsonOptions);

            var raw = await PostJsonAsync("/api/cosmetics/token/challenge", bodyJson, ct).ConfigureAwait(false);
            if (!raw.IsSuccess)
            {
                return BifrostHttpResult<BifrostRefreshChallengeResponse>.Fail(
                    raw.StatusCode, raw.ErrorCode, raw.ErrorMessage, raw.RetryAfter, raw.IsNetworkError);
            }

            try
            {
                RefreshChallengeDto? dto = JsonSerializer.Deserialize<RefreshChallengeDto>(raw.Value!, JsonOptions);
                if (dto is null || string.IsNullOrWhiteSpace(dto.Challenge))
                {
                    return BifrostHttpResult<BifrostRefreshChallengeResponse>.Fail(raw.StatusCode, "invalid_challenge_response", "Malformed refresh challenge response.");
                }

                return BifrostHttpResult<BifrostRefreshChallengeResponse>.Ok(
                    new BifrostRefreshChallengeResponse(dto.Challenge.Trim(), dto.ExpiresAtUnix),
                    raw.StatusCode);
            }
            catch (JsonException ex)
            {
                return BifrostHttpResult<BifrostRefreshChallengeResponse>.Fail(raw.StatusCode, "invalid_challenge_response", ex.Message);
            }
        }

        public async Task<BifrostHttpResult<BifrostIssuedTokenResponse>> RefreshTokenWithChallengeAsync(
            string challenge,
            byte[] devicePublicKey32,
            byte[] devicePrivateKeySeed32,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(challenge))
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(0, "invalid_challenge", "Challenge must not be empty.");
            }
            if (devicePublicKey32 is not { Length: CosmeticEntitlementVerifier.PublicKeyLength } ||
                devicePrivateKeySeed32 is not { Length: CosmeticEntitlementVerifier.PrivateKeySeedLength })
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(0, "invalid_device_key", "Device keypair must be 32 bytes.");
            }

            byte[] payload = BuildRefreshPopPayload(challenge, devicePublicKey32);
            byte[] popSig = SignPopPayload(payload, devicePrivateKeySeed32);
            string bodyJson = JsonSerializer.Serialize(new
            {
                devicePublicKeyBase64 = Convert.ToBase64String(devicePublicKey32),
                challenge,
                popSignatureBase64 = Convert.ToBase64String(popSig)
            }, JsonOptions);

            var raw = await PostJsonAsync("/api/cosmetics/token/refresh", bodyJson, ct).ConfigureAwait(false);
            return ParseIssuedTokenResponse(raw);
        }

        /// <summary>
        /// Requests a refresh challenge and exchanges a PoP signature for a fresh entitlement token,
        /// retrying once if the server returns HTTP 401 <c>invalid_challenge</c>.
        /// </summary>
        public async Task<BifrostHttpResult<BifrostIssuedTokenResponse>> RefreshTokenAsync(
            byte[] devicePublicKey32,
            byte[] devicePrivateKeySeed32,
            CancellationToken ct = default)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var chal = await RequestRefreshChallengeAsync(devicePublicKey32, ct).ConfigureAwait(false);
                if (!chal.IsSuccess || chal.Value is null)
                {
                    return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(
                        chal.StatusCode, chal.ErrorCode, chal.ErrorMessage, chal.RetryAfter, chal.IsNetworkError);
                }

                var refreshed = await RefreshTokenWithChallengeAsync(
                    chal.Value.Challenge,
                    devicePublicKey32,
                    devicePrivateKeySeed32,
                    ct).ConfigureAwait(false);

                if (refreshed.IsSuccess)
                {
                    return refreshed;
                }

                bool canRetryChallenge = attempt == 0 &&
                    refreshed.StatusCode == (int)HttpStatusCode.Unauthorized &&
                    string.Equals(refreshed.ErrorCode, "invalid_challenge", StringComparison.OrdinalIgnoreCase);
                if (!canRetryChallenge)
                {
                    return refreshed;
                }
            }

            return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(401, "invalid_challenge", "Challenge retry exhausted.");
        }

        private static BifrostHttpResult<BifrostIssuedTokenResponse> ParseIssuedTokenResponse(BifrostHttpResult<string> raw)
        {
            if (!raw.IsSuccess)
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(
                    raw.StatusCode, raw.ErrorCode, raw.ErrorMessage, raw.RetryAfter, raw.IsNetworkError);
            }

            try
            {
                IssuedTokenDto? dto = JsonSerializer.Deserialize<IssuedTokenDto>(raw.Value!, JsonOptions);
                if (dto is null || string.IsNullOrWhiteSpace(dto.TokenBase64))
                {
                    return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(raw.StatusCode, "invalid_token_response", "Missing tokenBase64.");
                }

                byte[] tokenBytes = Convert.FromBase64String(dto.TokenBase64.Trim());
                if (tokenBytes.Length == 0)
                {
                    return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(raw.StatusCode, "invalid_token_response", "Empty tokenBase64.");
                }

                return BifrostHttpResult<BifrostIssuedTokenResponse>.Ok(
                    new BifrostIssuedTokenResponse(
                        tokenBytes,
                        dto.ExpiresAtUnix,
                        dto.BalanceCultCoin,
                        dto.AccountName?.Trim() ?? string.Empty),
                    raw.StatusCode);
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                return BifrostHttpResult<BifrostIssuedTokenResponse>.Fail(raw.StatusCode, "invalid_token_response", ex.Message);
            }
        }

        private Task<BifrostHttpResult<string>> GetStringAsync(string relativePath, CancellationToken ct) =>
            SendAsync(HttpMethod.Get, relativePath, null, ct);

        private Task<BifrostHttpResult<string>> PostJsonAsync(string relativePath, string jsonBody, CancellationToken ct) =>
            SendAsync(HttpMethod.Post, relativePath, jsonBody, ct);

        private async Task<BifrostHttpResult<string>> SendAsync(
            HttpMethod method,
            string relativePath,
            string? jsonBody,
            CancellationToken ct)
        {
            if (_disposed || _http is null || string.IsNullOrEmpty(_baseUrl))
            {
                return BifrostHttpResult<string>.Fail(0, "network_disabled", "Bifrost network client is disabled.", isNetworkError: true);
            }

            string url = _baseUrl + relativePath;
            using var req = new HttpRequestMessage(method, url);
            if (jsonBody is not null)
            {
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            try
            {
                using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                int status = (int)resp.StatusCode;

                if (resp.IsSuccessStatusCode)
                {
                    return BifrostHttpResult<string>.Ok(text, status);
                }

                TimeSpan? retryAfter = ParseRetryAfter(resp);
                (string? errCode, string? errMsg) = ParseErrorEnvelope(text);
                return BifrostHttpResult<string>.Fail(status, errCode, errMsg, retryAfter, isNetworkError: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return BifrostHttpResult<string>.Fail(0, "network_error", ex.Message, isNetworkError: true);
            }
        }

        private TimeSpan? ParseRetryAfter(HttpResponseMessage resp)
        {
            var ra = resp.Headers.RetryAfter;
            if (ra is null)
            {
                return null;
            }

            if (ra.Delta.HasValue && ra.Delta.Value > TimeSpan.Zero)
            {
                return ra.Delta.Value;
            }

            if (ra.Date.HasValue)
            {
                TimeSpan diff = ra.Date.Value - _utcNow();
                if (diff > TimeSpan.Zero)
                {
                    return diff;
                }
            }

            return null;
        }

        private static (string? ErrorCode, string? ErrorMessage) ParseErrorEnvelope(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return (null, null);
            }

            try
            {
                ErrorEnvelopeDto? dto = JsonSerializer.Deserialize<ErrorEnvelopeDto>(text, JsonOptions);
                if (dto is not null)
                {
                    string? err = string.IsNullOrWhiteSpace(dto.Error) ? null : dto.Error.Trim();
                    string? msg = string.IsNullOrWhiteSpace(dto.Message) ? null : dto.Message.Trim();
                    return (err, msg ?? err);
                }
            }
            catch (JsonException)
            {
                // Fall through to raw body snippet.
            }

            string trimmed = text.Trim();
            return (null, trimmed.Length > 180 ? trimmed[..180] : trimmed);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http?.Dispose();
        }

        private sealed class WellKnownKeysDto
        {
            [JsonPropertyName("activeKeyId")]
            public string? ActiveKeyId { get; set; }

            [JsonPropertyName("keys")]
            public List<WellKnownKeyEntryDto>? Keys { get; set; }
        }

        private sealed class WellKnownKeyEntryDto
        {
            [JsonPropertyName("keyId")]
            public string? KeyId { get; set; }

            [JsonPropertyName("algorithm")]
            public string? Algorithm { get; set; }

            [JsonPropertyName("publicKeyBase64")]
            public string? PublicKeyBase64 { get; set; }
        }

        private sealed class CatalogDto
        {
            [JsonPropertyName("settlementCurrency")]
            public string? SettlementCurrency { get; set; }

            [JsonPropertyName("coinsPerEur")]
            public int CoinsPerEur { get; set; }

            [JsonPropertyName("eurToUsdDisplayRate")]
            public double EurToUsdDisplayRate { get; set; }

            [JsonPropertyName("items")]
            public List<CatalogItemDto>? Items { get; set; }
        }

        private sealed class CatalogItemDto
        {
            [JsonPropertyName("shortId")]
            public ushort ShortId { get; set; }

            [JsonPropertyName("skuId")]
            public string? SkuId { get; set; }

            [JsonPropertyName("displayName")]
            public string? DisplayName { get; set; }

            [JsonPropertyName("category")]
            public string? Category { get; set; }

            [JsonPropertyName("slot")]
            public string? Slot { get; set; }

            [JsonPropertyName("priceCoins")]
            public long PriceCoins { get; set; }

            [JsonPropertyName("eurCents")]
            public long EurCents { get; set; }

            [JsonPropertyName("usdCentsApprox")]
            public long UsdCentsApprox { get; set; }
        }

        private sealed class DeviceClaimDto
        {
            [JsonPropertyName("claimId")]
            public Guid ClaimId { get; set; }

            [JsonPropertyName("userCode")]
            public string? UserCode { get; set; }

            [JsonPropertyName("verificationUrl")]
            public string? VerificationUrl { get; set; }

            [JsonPropertyName("expiresAtUnix")]
            public long ExpiresAtUnix { get; set; }

            [JsonPropertyName("pollIntervalSeconds")]
            public int PollIntervalSeconds { get; set; }
        }

        private sealed class RefreshChallengeDto
        {
            [JsonPropertyName("challenge")]
            public string? Challenge { get; set; }

            [JsonPropertyName("expiresAtUnix")]
            public long ExpiresAtUnix { get; set; }
        }

        private sealed class IssuedTokenDto
        {
            [JsonPropertyName("tokenBase64")]
            public string? TokenBase64 { get; set; }

            [JsonPropertyName("expiresAtUnix")]
            public long ExpiresAtUnix { get; set; }

            [JsonPropertyName("balanceCultCoin")]
            public long BalanceCultCoin { get; set; }

            [JsonPropertyName("accountName")]
            public string? AccountName { get; set; }
        }

        private sealed class ErrorEnvelopeDto
        {
            [JsonPropertyName("error")]
            public string? Error { get; set; }

            [JsonPropertyName("message")]
            public string? Message { get; set; }
        }
    }

    /// <summary>
    /// Client-side Bifrost entitlement lifecycle coordinator:
    /// verifies cached and newly issued tokens offline via Ed25519 + device public key before writing
    /// <see cref="CosmeticEntitlementStore"/>, polls device claims with >= 5s / Retry-After backoff,
    /// refreshes silently via PoP, and gates all network I/O behind <c>enableNetwork</c>.
    /// </summary>
    public sealed class CosmeticEntitlementService : IDisposable
    {
        public const int MinPollIntervalSeconds = 5;

        private readonly object _gate = new();
        private readonly CosmeticEntitlementStore _store;
        private readonly bool _enableNetwork;
        private readonly string _baseUrl;
        private readonly IReadOnlyDictionary<string, byte[]>? _explicitKeys;
        private readonly BifrostCosmeticsClient? _client;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
        private readonly CancellationTokenSource _lifetimeCts = new();

        private IReadOnlyDictionary<string, byte[]> _trustedIssuerKeys;
        private CancellationTokenSource? _claimCts;
        private CancellationTokenSource? _refreshCts;
        private Task? _activeClaimTask;
        private long _authEpoch;

        private bool _isLinked;
        private IReadOnlySet<ushort> _verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
        private string? _accountName;
        private long? _balanceCultCoin;
        private long _tokenExpiresAtUnix;
        private BifrostActiveClaim? _activeClaim;
        private BifrostCatalogSnapshot? _catalog;
        private string _statusMessage = string.Empty;
        private bool _statusIsError;
        private bool _isBusy;
        private bool _keysRefreshedOnce;
        private int _version;
        private bool _disposed;

        public CosmeticEntitlementService(
            CosmeticEntitlementStore store,
            string? bifrostBaseUrl = null,
            bool enableNetwork = false,
            IReadOnlyDictionary<string, byte[]>? explicitTrustedIssuerKeys = null,
            HttpMessageHandler? httpHandler = null,
            Func<DateTimeOffset>? utcNowProvider = null,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _baseUrl = BifrostCosmeticsClient.NormalizeBaseUrl(bifrostBaseUrl ?? BifrostCosmeticsClient.DefaultBaseUrl);
            _enableNetwork = enableNetwork && !string.IsNullOrEmpty(_baseUrl);
            _explicitKeys = explicitTrustedIssuerKeys;
            _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
            _trustedIssuerKeys = CosmeticTrustedKeys.TryMergeKeys(
                CosmeticTrustedKeys.DefaultKeys,
                fetchedKeys: null,
                explicitKeys: explicitTrustedIssuerKeys);

            if (_enableNetwork)
            {
                _client = new BifrostCosmeticsClient(
                    _baseUrl,
                    httpHandler,
                    utcNowProvider: _utcNow);
            }

            ReloadCachedStateFromStore();
        }

        public bool NetworkEnabled => _enableNetwork;
        public string BifrostBaseUrl => _baseUrl;
        public int Version => Volatile.Read(ref _version);

        public IReadOnlyDictionary<string, byte[]> TrustedIssuerKeys
        {
            get
            {
                lock (_gate)
                {
                    return _trustedIssuerKeys;
                }
            }
        }

        public CosmeticEntitlementSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                return new CosmeticEntitlementSnapshot(
                    IsLinked: _isLinked,
                    VerifiedSkuIds: _verifiedSkuIds,
                    AccountName: _accountName,
                    BalanceCultCoin: _balanceCultCoin,
                    TokenExpiresAtUnix: _tokenExpiresAtUnix,
                    ActiveClaim: _activeClaim,
                    Catalog: _catalog,
                    StatusMessage: _statusMessage,
                    StatusIsError: _statusIsError,
                    IsBusy: _isBusy,
                    NetworkEnabled: _enableNetwork,
                    BifrostBaseUrl: _baseUrl,
                    Version: _version);
            }
        }

        public void ReloadCachedStateFromStore()
        {
            CosmeticAuthCredentials creds = _store.LoadCredentials(createIfMissing: false);
            long nowSec = _utcNow().ToUnixTimeSeconds();

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (!creds.HasToken)
                {
                    _isLinked = false;
                    _verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
                    _accountName = null;
                    _balanceCultCoin = null;
                    _tokenExpiresAtUnix = 0;
                    _version++;
                    return;
                }

                if (TryVerifyTokenBytes(
                        creds.RawTokenBytes!,
                        creds.DevicePublicKey,
                        _trustedIssuerKeys,
                        nowSec,
                        out CosmeticEntitlementToken? decoded,
                        out string? failReason) && decoded is not null)
                {
                    _isLinked = true;
                    _verifiedSkuIds = new HashSet<ushort>(decoded.GrantedSkuIds);
                    _accountName = creds.AccountName;
                    _balanceCultCoin = creds.BalanceCultCoin;
                    _tokenExpiresAtUnix = decoded.ExpiresAtUnix;
                }
                else
                {
                    _isLinked = false;
                    _verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
                    _accountName = creds.AccountName;
                    _balanceCultCoin = creds.BalanceCultCoin;
                    _tokenExpiresAtUnix = 0;
                    if (!string.IsNullOrEmpty(failReason))
                    {
                        _statusMessage = $"Cached entitlement needs refresh ({failReason}).";
                        _statusIsError = false;
                    }
                }
                _version++;
            }
        }

        public void StartStartupSyncIfLinked()
        {
            long startEpoch;
            CancellationToken lifetimeToken;
            lock (_gate)
            {
                if (!_enableNetwork || _disposed || _claimCts is not null || _activeClaim is not null)
                {
                    return;
                }
                startEpoch = _authEpoch;
                lifetimeToken = _lifetimeCts.Token;
            }

            CosmeticAuthCredentials creds = _store.LoadCredentials(createIfMissing: false);
            if (!creds.HasToken)
            {
                return;
            }

            _ = RunBackgroundSafeAsync(async ct =>
            {
                lock (_gate)
                {
                    if (_disposed || startEpoch != _authEpoch || _claimCts is not null || _activeClaim is not null)
                    {
                        return;
                    }
                }
                await RefreshWellKnownKeysAsync(ct).ConfigureAwait(false);
                await RefreshCatalogAsync(ct).ConfigureAwait(false);
                await RefreshEntitlementCoreAsync(ct, expectedAuthEpoch: startEpoch, skipIfClaimActive: true).ConfigureAwait(false);
            }, lifetimeToken);
        }

        public void EnsureCatalogLoaded()
        {
            bool needsCatalog;
            bool needsKeys;
            CancellationToken lifetimeToken;
            lock (_gate)
            {
                if (!_enableNetwork || _disposed)
                {
                    return;
                }
                needsCatalog = _catalog is null;
                needsKeys = !_keysRefreshedOnce;
                if (!needsCatalog && !needsKeys)
                {
                    return;
                }
                lifetimeToken = _lifetimeCts.Token;
            }

            _ = RunBackgroundSafeAsync(async ct =>
            {
                if (needsKeys)
                {
                    await RefreshWellKnownKeysAsync(ct).ConfigureAwait(false);
                }
                if (needsCatalog)
                {
                    await RefreshCatalogAsync(ct).ConfigureAwait(false);
                }
            }, lifetimeToken);
        }

        public void StartDeviceClaim()
        {
            StartBackgroundWork(ct => BeginDeviceClaimAsync(ct));
        }

        public void StartRefreshEntitlement()
        {
            StartBackgroundWork(ct => RefreshEntitlementAsync(ct));
        }

        public void CancelDeviceClaim()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                bool hadClaim = _claimCts is not null || _activeClaim is not null;
                CancelCtsLocked(ref _claimCts);
                _activeClaimTask = null;
                if (hadClaim)
                {
                    _activeClaim = null;
                    _isBusy = false;
                    _statusMessage = "Bifrost link cancelled.";
                    _statusIsError = false;
                    _version++;
                }
            }
        }

        public void Unlink()
        {
            lock (_gate)
            {
                _authEpoch++;
                CancelCtsLocked(ref _claimCts);
                CancelCtsLocked(ref _refreshCts);
                _activeClaimTask = null;

                _store.ClearToken();

                _isLinked = false;
                _verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
                _accountName = null;
                _balanceCultCoin = null;
                _tokenExpiresAtUnix = 0;
                _activeClaim = null;
                _isBusy = false;
                _statusMessage = "Bifrost device unlinked.";
                _statusIsError = false;
                _version++;
            }
        }

        public async Task<bool> RefreshWellKnownKeysAsync(CancellationToken ct = default)
        {
            if (!_enableNetwork || _client is null)
            {
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
            }

            var res = await _client.GetWellKnownKeysAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null || res.Value.PublicKeysByKeyId.Count == 0)
            {
                return false;
            }

            IReadOnlyDictionary<string, byte[]> merged = CosmeticTrustedKeys.TryMergeKeys(
                CosmeticTrustedKeys.DefaultKeys,
                res.Value.PublicKeysByKeyId,
                _explicitKeys);

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
                _trustedIssuerKeys = merged;
                _keysRefreshedOnce = true;
                _version++;
            }
            return true;
        }

        public async Task<bool> RefreshCatalogAsync(CancellationToken ct = default)
        {
            if (!_enableNetwork || _client is null)
            {
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
            }

            var res = await _client.GetCatalogAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null)
            {
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
                _catalog = res.Value;
                _version++;
            }
            return true;
        }

        public async Task<BifrostActiveClaim?> BeginDeviceClaimAsync(CancellationToken ct = default)
        {
            if (!_enableNetwork || _client is null)
            {
                SetStatus("Bifrost network sync is disabled.", isError: true);
                return null;
            }

            CancellationTokenSource claimCts;
            CancellationToken claimToken;
            long authEpoch;
            bool needsKeys;
            bool needsCatalog;

            lock (_gate)
            {
                if (_disposed)
                {
                    return null;
                }

                _authEpoch++;
                CancelCtsLocked(ref _claimCts);
                CancelCtsLocked(ref _refreshCts);

                _activeClaim = null;
                _activeClaimTask = null;

                claimCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, ct);
                claimToken = claimCts.Token;
                _claimCts = claimCts;
                authEpoch = _authEpoch;

                _isBusy = true;
                _statusMessage = "Requesting Bifrost device link code...";
                _statusIsError = false;
                _version++;

                needsKeys = !_keysRefreshedOnce;
                needsCatalog = _catalog is null;
            }

            bool handedToPollLoop = false;
            try
            {
                if (needsKeys)
                {
                    await RefreshWellKnownKeysAsync(claimToken).ConfigureAwait(false);
                }
                if (needsCatalog)
                {
                    await RefreshCatalogAsync(claimToken).ConfigureAwait(false);
                }

                CosmeticAuthCredentials creds = _store.LoadCredentials(createIfMissing: true);
                var createRes = await _client.CreateDeviceClaimAsync(creds.DevicePublicKey, claimToken).ConfigureAwait(false);
                if (!createRes.IsSuccess || createRes.Value is null)
                {
                    lock (_gate)
                    {
                        if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_claimCts, claimCts))
                        {
                            _claimCts = null;
                            _isBusy = false;
                            _statusMessage = $"Failed to start Bifrost link: {createRes.DisplayError}";
                            _statusIsError = true;
                            _version++;
                        }
                    }
                    return null;
                }

                var claimResp = createRes.Value;
                int pollSec = Math.Max(MinPollIntervalSeconds, claimResp.PollIntervalSeconds);
                var activeClaim = new BifrostActiveClaim(
                    claimResp.ClaimId,
                    claimResp.UserCode,
                    claimResp.VerificationUrl,
                    claimResp.ExpiresAtUnix,
                    pollSec);

                lock (_gate)
                {
                    if (_disposed ||
                        authEpoch != _authEpoch ||
                        !ReferenceEquals(_claimCts, claimCts) ||
                        claimToken.IsCancellationRequested)
                    {
                        return null;
                    }

                    _activeClaim = activeClaim;
                    _isBusy = false;
                    _statusMessage = $"Enter code {activeClaim.UserCode} on Bifrost to approve this device.";
                    _statusIsError = false;
                    _version++;
                    _activeClaimTask = PollClaimLoopAsync(
                        activeClaim,
                        authEpoch,
                        claimCts,
                        creds.DevicePublicKey,
                        creds.DevicePrivateKeySeed,
                        claimToken);
                    handedToPollLoop = true;
                }

                return activeClaim;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_claimCts, claimCts))
                    {
                        _claimCts = null;
                        _isBusy = false;
                        _statusMessage = "Bifrost link cancelled.";
                        _statusIsError = false;
                        _version++;
                    }
                }
                throw;
            }
            catch
            {
                lock (_gate)
                {
                    if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_claimCts, claimCts))
                    {
                        _claimCts = null;
                        _isBusy = false;
                        _version++;
                    }
                }
                throw;
            }
            finally
            {
                if (!handedToPollLoop)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_claimCts, claimCts))
                        {
                            _claimCts = null;
                        }
                    }
                    claimCts.Dispose();
                }
            }
        }

        public Task? ActiveClaimPollTask
        {
            get
            {
                lock (_gate)
                {
                    return _activeClaimTask;
                }
            }
        }

        private async Task PollClaimLoopAsync(
            BifrostActiveClaim claim,
            long authEpoch,
            CancellationTokenSource claimCts,
            byte[] devicePublicKey32,
            byte[] devicePrivateKeySeed32,
            CancellationToken ct)
        {
            int baseIntervalSec = Math.Max(MinPollIntervalSeconds, claim.PollIntervalSeconds);
            TimeSpan nextDelay = TimeSpan.FromSeconds(baseIntervalSec);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _delayAsync(nextDelay, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !IsCurrentActiveClaim(claim.ClaimId, authEpoch))
                    {
                        return;
                    }

                    long nowSec = _utcNow().ToUnixTimeSeconds();
                    if (nowSec > claim.ExpiresAtUnix)
                    {
                        FinishClaimWithError(claim.ClaimId, authEpoch, "Device link code expired.");
                        return;
                    }

                    var res = await _client!.ExchangeDeviceClaimTokenAsync(
                        claim.ClaimId,
                        devicePublicKey32,
                        devicePrivateKeySeed32,
                        ct).ConfigureAwait(false);

                    if (ct.IsCancellationRequested || !IsCurrentActiveClaim(claim.ClaimId, authEpoch))
                    {
                        return;
                    }

                    if (res.IsSuccess && res.Value is not null)
                    {
                        (bool verified, string? verifyError) = VerifyAndPersistIssuedToken(
                            res.Value.TokenBytes,
                            res.Value.AccountName,
                            res.Value.BalanceCultCoin,
                            _utcNow().ToUnixTimeSeconds(),
                            expectedClaimId: claim.ClaimId,
                            expectedAuthEpoch: authEpoch);

                        if (!verified && verifyError is not null)
                        {
                            FinishClaimWithError(claim.ClaimId, authEpoch, $"Issued token rejected: {verifyError}");
                        }
                        return;
                    }

                    if (res.StatusCode == (int)HttpStatusCode.TooManyRequests)
                    {
                        TimeSpan minBackoff = TimeSpan.FromSeconds(MinPollIntervalSeconds);
                        nextDelay = res.RetryAfter.HasValue && res.RetryAfter.Value > minBackoff
                            ? res.RetryAfter.Value
                            : TimeSpan.FromSeconds(Math.Max(MinPollIntervalSeconds, baseIntervalSec * 2));
                        continue;
                    }

                    if (res.StatusCode == (int)HttpStatusCode.BadRequest &&
                        string.Equals(res.ErrorCode, "authorization_pending", StringComparison.OrdinalIgnoreCase))
                    {
                        nextDelay = TimeSpan.FromSeconds(baseIntervalSec);
                        continue;
                    }

                    if (res.IsNetworkError || res.StatusCode == (int)HttpStatusCode.ServiceUnavailable)
                    {
                        nextDelay = TimeSpan.FromSeconds(baseIntervalSec);
                        continue;
                    }

                    // Terminal failure (expired_token, access_denied, account_suspended, invalid_pop, already_consumed, 404).
                    // Never overwrite any existing valid token in CosmeticEntitlementStore.
                    FinishClaimWithError(claim.ClaimId, authEpoch, $"Bifrost link ended: {res.DisplayError}");
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancelled cleanly.
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_claimCts, claimCts))
                    {
                        _claimCts = null;
                        _activeClaimTask = null;
                    }
                }
                claimCts.Dispose();
            }
        }

        public Task<bool> RefreshEntitlementAsync(CancellationToken ct = default) =>
            RefreshEntitlementCoreAsync(ct);

        private async Task<bool> RefreshEntitlementCoreAsync(
            CancellationToken ct,
            long? expectedAuthEpoch = null,
            bool skipIfClaimActive = false)
        {
            if (!_enableNetwork || _client is null)
            {
                SetStatus("Bifrost network sync is disabled.", isError: true);
                return false;
            }

            CancellationTokenSource refreshCts;
            CancellationToken refreshToken;
            long authEpoch;

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
                if (expectedAuthEpoch.HasValue && expectedAuthEpoch.Value != _authEpoch)
                {
                    return false;
                }
                if (skipIfClaimActive && (_claimCts is not null || _activeClaim is not null))
                {
                    return false;
                }

                CancelCtsLocked(ref _refreshCts);

                refreshCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, ct);
                refreshToken = refreshCts.Token;
                _refreshCts = refreshCts;
                authEpoch = _authEpoch;

                _isBusy = true;
                _statusMessage = "Syncing Bifrost entitlements...";
                _statusIsError = false;
                _version++;
            }

            try
            {
                await RefreshWellKnownKeysAsync(refreshToken).ConfigureAwait(false);
                await RefreshCatalogAsync(refreshToken).ConfigureAwait(false);

                CosmeticAuthCredentials creds = _store.LoadCredentials(createIfMissing: false);
                var res = await _client.RefreshTokenAsync(creds.DevicePublicKey, creds.DevicePrivateKeySeed, refreshToken).ConfigureAwait(false);

                if (res.IsSuccess && res.Value is not null)
                {
                    (bool ok, string? err) = VerifyAndPersistIssuedToken(
                        res.Value.TokenBytes,
                        res.Value.AccountName,
                        res.Value.BalanceCultCoin,
                        _utcNow().ToUnixTimeSeconds(),
                        expectedAuthEpoch: authEpoch,
                        expectedRefreshCts: refreshCts);
                    if (!ok && err is not null)
                    {
                        lock (_gate)
                        {
                            if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_refreshCts, refreshCts))
                            {
                                _isBusy = false;
                                _statusMessage = $"Refreshed token rejected: {err}";
                                _statusIsError = true;
                                _version++;
                            }
                        }
                    }
                    return ok;
                }

                if (res.StatusCode == (int)HttpStatusCode.NotFound ||
                    string.Equals(res.ErrorCode, "device_not_bound", StringComparison.OrdinalIgnoreCase))
                {
                    // Server revoked / unbound this device: clear stale token while retaining the device Ed25519 keypair.
                    lock (_gate)
                    {
                        if (_disposed || authEpoch != _authEpoch || !ReferenceEquals(_refreshCts, refreshCts))
                        {
                            return false;
                        }

                        _store.ClearToken();
                        _isLinked = false;
                        _verifiedSkuIds = CosmeticEntitlementVerifier.EmptySkuSet;
                        _accountName = null;
                        _balanceCultCoin = null;
                        _tokenExpiresAtUnix = 0;
                        _isBusy = false;
                        _statusMessage = "Device is not bound on Bifrost. Click LINK BIFROST to bind.";
                        _statusIsError = true;
                        _version++;
                    }
                    return false;
                }

                // Preserve any cached valid token on 503 / 429 / network errors.
                lock (_gate)
                {
                    if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_refreshCts, refreshCts))
                    {
                        _isBusy = false;
                        _statusMessage = $"Bifrost sync failed: {res.DisplayError}";
                        _statusIsError = true;
                        _version++;
                    }
                }
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_refreshCts, refreshCts))
                    {
                        _isBusy = false;
                        _version++;
                    }
                }
                throw;
            }
            catch
            {
                lock (_gate)
                {
                    if (!_disposed && authEpoch == _authEpoch && ReferenceEquals(_refreshCts, refreshCts))
                    {
                        _isBusy = false;
                        _version++;
                    }
                }
                throw;
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_refreshCts, refreshCts))
                    {
                        _refreshCts = null;
                    }
                }
                refreshCts.Dispose();
            }
        }

        internal (bool IsValid, string? Error) VerifyAndPersistIssuedToken(
            byte[] tokenBytes,
            string? accountName,
            long? balanceCultCoin,
            long nowUtcSec,
            Guid? expectedClaimId = null,
            long? expectedAuthEpoch = null,
            CancellationTokenSource? expectedRefreshCts = null)
        {
            CosmeticAuthCredentials creds = _store.LoadCredentials(createIfMissing: false);
            IReadOnlyDictionary<string, byte[]> keys;
            lock (_gate)
            {
                if (_disposed ||
                    (expectedAuthEpoch.HasValue && expectedAuthEpoch.Value != _authEpoch) ||
                    (expectedRefreshCts is not null && !ReferenceEquals(_refreshCts, expectedRefreshCts)) ||
                    (expectedClaimId.HasValue && (_activeClaim is null || _activeClaim.ClaimId != expectedClaimId.Value)))
                {
                    return (false, null);
                }
                keys = _trustedIssuerKeys;
            }

            if (!TryVerifyTokenBytes(
                    tokenBytes,
                    creds.DevicePublicKey,
                    keys,
                    nowUtcSec,
                    out CosmeticEntitlementToken? decoded,
                    out string? error) || decoded is null)
            {
                return (false, error ?? "Invalid token.");
            }

            lock (_gate)
            {
                if (_disposed ||
                    (expectedAuthEpoch.HasValue && expectedAuthEpoch.Value != _authEpoch) ||
                    (expectedRefreshCts is not null && !ReferenceEquals(_refreshCts, expectedRefreshCts)) ||
                    (expectedClaimId.HasValue && (_activeClaim is null || _activeClaim.ClaimId != expectedClaimId.Value)))
                {
                    return (false, null);
                }

                _store.SaveEntitlementSession(tokenBytes, accountName, balanceCultCoin, nowUtcSec);
                _isLinked = true;
                _verifiedSkuIds = new HashSet<ushort>(decoded.GrantedSkuIds);
                _accountName = string.IsNullOrWhiteSpace(accountName) ? decoded.AccountId : accountName.Trim();
                _balanceCultCoin = balanceCultCoin;
                _tokenExpiresAtUnix = decoded.ExpiresAtUnix;
                if (!expectedClaimId.HasValue || (_activeClaim is not null && _activeClaim.ClaimId == expectedClaimId.Value))
                {
                    _activeClaim = null;
                    CancelCtsLocked(ref _claimCts);
                    _activeClaimTask = null;
                }
                if (expectedClaimId.HasValue)
                {
                    CancelCtsLocked(ref _refreshCts);
                }
                _isBusy = false;
                string balText = balanceCultCoin.HasValue ? $" ({balanceCultCoin.Value} CC)" : string.Empty;
                _statusMessage = $"Synced {_accountName}{balText} — {_verifiedSkuIds.Count}/20 owned.";
                _statusIsError = false;
                _version++;
            }

            return (true, null);
        }

        public static bool TryVerifyTokenBytes(
            byte[] rawTokenBytes,
            ReadOnlySpan<byte> expectedDevicePublicKey32,
            IReadOnlyDictionary<string, byte[]> trustedIssuerKeys,
            long nowUtcSec,
            out CosmeticEntitlementToken? token,
            out string? failureReason)
        {
            token = null;
            failureReason = null;

            if (rawTokenBytes is not { Length: > 0 })
            {
                failureReason = "Missing entitlement token.";
                return false;
            }

            if (!CosmeticEntitlementTokenCodec.TryDecode(rawTokenBytes, out CosmeticEntitlementToken? decoded, out ReadOnlySpan<byte> signingPayload) ||
                decoded is null)
            {
                failureReason = "Malformed entitlement token.";
                return false;
            }

            if (expectedDevicePublicKey32.Length != CosmeticEntitlementVerifier.PublicKeyLength ||
                !CryptographicOperations.FixedTimeEquals(decoded.DevicePublicKey, expectedDevicePublicKey32))
            {
                failureReason = "Token device public key mismatch.";
                return false;
            }

            if (trustedIssuerKeys is null ||
                !trustedIssuerKeys.TryGetValue(decoded.KeyId, out byte[]? issuerPub) ||
                issuerPub is null ||
                issuerPub.Length != CosmeticEntitlementVerifier.PublicKeyLength)
            {
                failureReason = $"Untrusted issuer KeyId '{decoded.KeyId}'.";
                return false;
            }

            if (!Ed25519.Verify(decoded.IssuerSignature, 0, issuerPub, 0, rawTokenBytes, 0, signingPayload.Length))
            {
                failureReason = "Invalid issuer Ed25519 signature.";
                return false;
            }

            if (decoded.IssuedAtUnix > decoded.ExpiresAtUnix)
            {
                failureReason = "Invalid token validity window.";
                return false;
            }

            if (decoded.IssuedAtUnix > nowUtcSec + CosmeticEntitlementVerifier.MaxClockSkewFutureSeconds)
            {
                failureReason = "Token issued in the future.";
                return false;
            }

            if (nowUtcSec > decoded.ExpiresAtUnix)
            {
                failureReason = "Entitlement token expired.";
                return false;
            }

            token = decoded;
            return true;
        }

        private bool IsCurrentActiveClaim(Guid claimId, long authEpoch)
        {
            lock (_gate)
            {
                return !_disposed &&
                    authEpoch == _authEpoch &&
                    _activeClaim is not null &&
                    _activeClaim.ClaimId == claimId;
            }
        }

        private void FinishClaimWithError(Guid claimId, long authEpoch, string message)
        {
            lock (_gate)
            {
                if (_disposed ||
                    authEpoch != _authEpoch ||
                    _activeClaim is null ||
                    _activeClaim.ClaimId != claimId)
                {
                    return;
                }
                _activeClaim = null;
                CancelCtsLocked(ref _claimCts);
                _activeClaimTask = null;
                _isBusy = false;
                _statusMessage = message;
                _statusIsError = true;
                _version++;
            }
        }

        private void SetStatus(string message, bool isError, bool clearBusy = false)
        {
            lock (_gate)
            {
                SetStatusLocked(message, isError, clearBusy);
            }
        }

        private void SetStatusLocked(string message, bool isError, bool clearBusy = false)
        {
            if (_disposed)
            {
                return;
            }
            if (clearBusy)
            {
                _isBusy = false;
            }
            _statusMessage = message;
            _statusIsError = isError;
            _version++;
        }

        private void StartBackgroundWork(Func<CancellationToken, Task> work)
        {
            CancellationToken lifetimeToken;
            lock (_gate)
            {
                if (!_enableNetwork || _disposed)
                {
                    return;
                }
                lifetimeToken = _lifetimeCts.Token;
            }

            _ = RunBackgroundSafeAsync(work, lifetimeToken);
        }

        private async Task RunBackgroundSafeAsync(Func<CancellationToken, Task> work, CancellationToken lifetimeToken)
        {
            try
            {
                await work(lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on dispose or cancel.
            }
            catch (Exception ex)
            {
                SetStatus($"Bifrost sync error: {ex.Message}", isError: true, clearBusy: true);
            }
        }

        private static void CancelCtsLocked(ref CancellationTokenSource? cts)
        {
            if (cts is not null)
            {
                try { cts.Cancel(); } catch { }
                cts = null;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _authEpoch++;
                CancelCtsLocked(ref _claimCts);
                CancelCtsLocked(ref _refreshCts);
                _activeClaimTask = null;
            }

            try { _lifetimeCts.Cancel(); } catch { }
            _lifetimeCts.Dispose();
            _client?.Dispose();
        }
    }

    /// <summary>
    /// Periodic non-blocking server background fetcher for <c>/.well-known/rtd-cosmetic-keys</c>.
    /// Merges rotated Bifrost keys onto <see cref="CosmeticTrustedKeys.DefaultKeys"/> while always keeping
    /// explicit CLI/env issuer keys authoritative and retaining the last valid key snapshot on errors.
    /// </summary>
    public sealed class BifrostTrustedKeysRefresher : IDisposable
    {
        public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(5);

        private readonly BifrostCosmeticsClient _client;
        private readonly IReadOnlyDictionary<string, byte[]> _explicitKeys;
        private readonly Action<IReadOnlyDictionary<string, byte[]>> _onKeysUpdated;
        private readonly Action<string>? _log;
        private readonly TimeSpan _refreshInterval;
        private readonly CancellationTokenSource _cts = new();
        private IReadOnlyDictionary<string, byte[]> _currentKeys;
        private Task? _loopTask;
        private bool _disposed;

        public BifrostTrustedKeysRefresher(
            string bifrostBaseUrl,
            IReadOnlyDictionary<string, byte[]>? explicitKeys,
            Action<IReadOnlyDictionary<string, byte[]>> onKeysUpdated,
            Action<string>? log = null,
            TimeSpan? refreshInterval = null,
            HttpMessageHandler? httpHandler = null,
            bool startImmediately = true)
        {
            _onKeysUpdated = onKeysUpdated ?? throw new ArgumentNullException(nameof(onKeysUpdated));
            _log = log;
            _refreshInterval = refreshInterval.HasValue && refreshInterval.Value > TimeSpan.Zero
                ? refreshInterval.Value
                : DefaultRefreshInterval;
            _explicitKeys = CosmeticTrustedKeys.TryMergeKeys(null, null, explicitKeys);
            _currentKeys = CosmeticTrustedKeys.TryMergeKeys(CosmeticTrustedKeys.DefaultKeys, null, _explicitKeys);
            _client = new BifrostCosmeticsClient(bifrostBaseUrl, httpHandler);

            if (startImmediately && !string.IsNullOrEmpty(_client.BaseUrl))
            {
                _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
            }
        }

        public IReadOnlyDictionary<string, byte[]> CurrentKeys => Volatile.Read(ref _currentKeys);

        public async Task<bool> RefreshOnceAsync(CancellationToken ct = default)
        {
            if (_disposed || string.IsNullOrEmpty(_client.BaseUrl))
            {
                return false;
            }

            var res = await _client.GetWellKnownKeysAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccess || res.Value is null || res.Value.PublicKeysByKeyId.Count == 0)
            {
                return false;
            }

            IReadOnlyDictionary<string, byte[]> merged = CosmeticTrustedKeys.TryMergeKeys(
                CosmeticTrustedKeys.DefaultKeys,
                res.Value.PublicKeysByKeyId,
                _explicitKeys);

            IReadOnlyDictionary<string, byte[]> previous = Volatile.Read(ref _currentKeys);
            if (!KeyMapsEqual(previous, merged))
            {
                Volatile.Write(ref _currentKeys, merged);
                _onKeysUpdated(merged);
                _log?.Invoke(
                    $"Bifrost trusted cosmetic keys updated (active={res.Value.ActiveKeyId}, count={merged.Count}).");
            }

            return true;
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RefreshOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Bifrost trusted key refresh warning: {ex.Message}");
                }

                try
                {
                    await Task.Delay(_refreshInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private static bool KeyMapsEqual(
            IReadOnlyDictionary<string, byte[]> a,
            IReadOnlyDictionary<string, byte[]> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }

            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out byte[]? other) ||
                    !CryptographicOperations.FixedTimeEquals(kv.Value, other))
                {
                    return false;
                }
            }

            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
            _client.Dispose();
        }
    }
}
