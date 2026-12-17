using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Net;
using Xunit;

namespace RustToDust.Tests;

public sealed class Cut28dBifrostCosmeticsTests
{
    private static readonly CosmeticLoadout FullRequestedLoadout = new()
    {
        LiveryId = "livery.valere_brass",           // 102
        DorsalBoltOnId = "bolton.imperial_halo",    // 201
        ShoulderBoltOnId = "bolton.pauldron_vanes", // 205
        PodAccentId = "pod.imperial_gold"           // 302
    };

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> _handler;
        public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

        public MockHttpHandler(Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            Requests.Enqueue((request.Method, request.RequestUri?.PathAndQuery ?? string.Empty, body));
            return await _handler(request, body).ConfigureAwait(false);
        }
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, object payload, TimeSpan? retryAfter = null)
    {
        var resp = new HttpResponseMessage(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (retryAfter.HasValue)
        {
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
        }
        return resp;
    }

    private static object BuildLaunchCatalogPayload()
    {
        var items = CosmeticCatalog.All.Select(def =>
        {
            long price = def.ShortId switch
            {
                >= 101 and <= 108 => 200,
                >= 201 and <= 207 => 300,
                301 => 100,
                >= 302 and <= 305 => 150,
                _ => 200
            };
            return new
            {
                shortId = def.ShortId,
                skuId = def.Id,
                displayName = def.DisplayName,
                category = def.Category.ToString(),
                slot = def.Slot.ToString(),
                priceCoins = price,
                eurCents = price,
                usdCentsApprox = (long)Math.Round(price * 1.08, MidpointRounding.AwayFromZero)
            };
        }).ToArray();

        return new
        {
            settlementCurrency = "EUR",
            coinsPerEur = 100,
            eurToUsdDisplayRate = 1.08,
            items
        };
    }

    [Fact]
    public void PoP_Payloads_Match_Bifrost_Contract()
    {
        var (devPriv, devPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        Guid claimId = Guid.Parse("7b3299e6-3a28-4d0d-9d42-9c7482f10a15");

        byte[] claimPayload = BifrostCosmeticsClient.BuildClaimPopPayload(claimId, devPub);
        byte[] expectedClaimTag = Encoding.ASCII.GetBytes("rtd.bifrost.claim.v1\0");
        byte[] expectedClaimIdBytes = Encoding.UTF8.GetBytes(claimId.ToString("D"));
        byte[] expectedClaim = expectedClaimTag.Concat(expectedClaimIdBytes).Concat(devPub).ToArray();
        Assert.Equal(expectedClaim, claimPayload);

        byte[] claimSig = BifrostCosmeticsClient.SignPopPayload(claimPayload, devPriv);
        Assert.Equal(64, claimSig.Length);
        Assert.True(Ed25519.Verify(claimSig, 0, devPub, 0, claimPayload, 0, claimPayload.Length));

        const string challenge = "chal-nonce-2026-12-17";
        byte[] refreshPayload = BifrostCosmeticsClient.BuildRefreshPopPayload(challenge, devPub);
        byte[] expectedRefreshTag = Encoding.ASCII.GetBytes("rtd.bifrost.refresh.v1\0");
        byte[] expectedChallengeBytes = Encoding.UTF8.GetBytes(challenge);
        byte[] expectedRefresh = expectedRefreshTag.Concat(expectedChallengeBytes).Concat(devPub).ToArray();
        Assert.Equal(expectedRefresh, refreshPayload);

        byte[] refreshSig = BifrostCosmeticsClient.SignPopPayload(refreshPayload, devPriv);
        Assert.Equal(64, refreshSig.Length);
        Assert.True(Ed25519.Verify(refreshSig, 0, devPub, 0, refreshPayload, 0, refreshPayload.Length));

        // Cross-tag signature must fail verification
        Assert.False(Ed25519.Verify(claimSig, 0, devPub, 0, refreshPayload, 0, refreshPayload.Length));
    }

    [Fact]
    public async Task WellKnownKeys_And_Catalog_Parse_And_Merge_With_Failure_Preservation()
    {
        var (_, rot1Pub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (_, rot2Pub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (_, explicitPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (_, fetchedOverrideAttemptPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();

        Assert.True(CosmeticTrustedKeys.IsValidKeyId(CosmeticTrustedKeys.DefaultBifrostKeyId));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId("bad:key"));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId("bad=key"));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId("bad,key"));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId("bad;key"));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId("bad key"));
        Assert.False(CosmeticTrustedKeys.IsValidKeyId(""));

        bool return503 = false;
        using var handler = new MockHttpHandler((req, _) =>
        {
            if (return503)
            {
                return Task.FromResult(JsonResp(HttpStatusCode.ServiceUnavailable, new { error = "unavailable" }));
            }

            if (req.RequestUri!.AbsolutePath == "/.well-known/rtd-cosmetic-keys")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                {
                    activeKeyId = "rot_2027_01",
                    keys = new object[]
                    {
                        new { keyId = "rot_2026_12", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(rot1Pub) },
                        new { keyId = "rot_2027_01", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(rot2Pub) },
                        new { keyId = "explicit_pin", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(fetchedOverrideAttemptPub) },
                        // Invalid entries that must be rejected:
                        new { keyId = "bad_alg", algorithm = "RSA", publicKeyBase64 = Convert.ToBase64String(rot1Pub) },
                        new { keyId = "bad_len", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(new byte[16]) },
                        new { keyId = "bad:delim", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(rot1Pub) }
                    }
                }));
            }

            if (req.RequestUri.AbsolutePath == "/api/cosmetics/catalog")
            {
                return Task.FromResult(JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload()));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new BifrostCosmeticsClient("https://bifrost.test", handler);
        var keysRes = await client.GetWellKnownKeysAsync();
        Assert.True(keysRes.IsSuccess, keysRes.DisplayError);
        Assert.Equal("rot_2027_01", keysRes.Value!.ActiveKeyId);
        Assert.Equal(3, keysRes.Value.PublicKeysByKeyId.Count);
        Assert.False(keysRes.Value.PublicKeysByKeyId.ContainsKey("bad_alg"));
        Assert.False(keysRes.Value.PublicKeysByKeyId.ContainsKey("bad_len"));
        Assert.False(keysRes.Value.PublicKeysByKeyId.ContainsKey("bad:delim"));

        var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["explicit_pin"] = explicitPub
        };
        var merged = CosmeticTrustedKeys.TryMergeKeys(
            CosmeticTrustedKeys.DefaultKeys,
            keysRes.Value.PublicKeysByKeyId,
            explicitKeys);
        Assert.Equal(explicitPub, merged["explicit_pin"]);
        Assert.Equal(rot1Pub, merged["rot_2026_12"]);
        Assert.Equal(rot2Pub, merged["rot_2027_01"]);
        Assert.True(merged.ContainsKey(CosmeticTrustedKeys.DefaultBifrostKeyId));

        // Verify catalog parses all 20 launch SKUs with exact EUR / CultCoin / USD pricing
        var catRes = await client.GetCatalogAsync();
        Assert.True(catRes.IsSuccess, catRes.DisplayError);
        Assert.Equal("EUR", catRes.Value!.SettlementCurrency);
        Assert.Equal(100, catRes.Value.CoinsPerEur);
        Assert.Equal(1.08, catRes.Value.EurToUsdDisplayRate, precision: 4);
        Assert.Equal(20, catRes.Value.ByShortId.Count);
        Assert.Equal(200, catRes.Value.ByShortId[101].PriceCoins);
        Assert.Equal(300, catRes.Value.ByShortId[201].PriceCoins);
        Assert.Equal(100, catRes.Value.ByShortId[301].PriceCoins);
        Assert.Equal(150, catRes.Value.ByShortId[302].PriceCoins);

        // Preserve pinned keys when service fails with 503
        return503 = true;
        var store = new CosmeticEntitlementStore(null);
        using var service = new CosmeticEntitlementService(
            store, "https://bifrost.test", enableNetwork: true, explicitKeys, handler);
        Assert.False(await service.RefreshWellKnownKeysAsync());
        Assert.True(service.TrustedIssuerKeys.ContainsKey(CosmeticTrustedKeys.DefaultBifrostKeyId));
        Assert.Equal(explicitPub, service.TrustedIssuerKeys["explicit_pin"]);
    }

    [Fact]
    public async Task DeviceClaim_Poll_RetryAfter_Deny_Expire_And_SignatureGate()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (otherIssuerPriv, _) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (_, wrongDevPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;
        Guid claimId = Guid.NewGuid();
        int pollCount = 0;

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-claim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            CosmeticAuthCredentials deviceCreds = store.LoadCredentials(createIfMissing: true);

            byte[] approvedToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-claim-1", "test_k1", nowSec - 10, nowSec + 3600,
                deviceCreds.DevicePublicKey, new ushort[] { 102, 201 }, issuerPriv);

            string tokenPollMode = "success_flow";

            using var handler = new MockHttpHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "test_k1",
                        keys = new[] { new { keyId = "test_k1", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    }));
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload()));
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    claimId = Guid.NewGuid();
                    pollCount = 0;
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        claimId,
                        userCode = "RTD-ABCD-EFGH",
                        verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-ABCD-EFGH",
                        expiresAtUnix = nowSec + 600,
                        pollIntervalSeconds = 1 // deliberately < 5 to verify >= 5s clamp
                    }));
                }
                if (path == $"/api/cosmetics/device-claims/{claimId:D}/token")
                {
                    pollCount++;
                    if (tokenPollMode == "success_flow")
                    {
                        if (pollCount == 1)
                        {
                            return Task.FromResult(JsonResp(HttpStatusCode.BadRequest, new { error = "authorization_pending" }));
                        }
                        if (pollCount == 2)
                        {
                            return Task.FromResult(JsonResp(HttpStatusCode.TooManyRequests, new { error = "rate_limited" }, TimeSpan.FromSeconds(11)));
                        }
                        return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(approvedToken),
                            expiresAtUnix = nowSec + 3600,
                            balanceCultCoin = 850L,
                            accountName = "Aurelia"
                        }));
                    }
                    if (tokenPollMode == "access_denied")
                    {
                        return Task.FromResult(JsonResp(HttpStatusCode.Forbidden, new { error = "access_denied", message = "User denied." }));
                    }
                    if (tokenPollMode == "expired_token")
                    {
                        return Task.FromResult(JsonResp(HttpStatusCode.BadRequest, new { error = "expired_token", message = "Claim expired." }));
                    }
                    if (tokenPollMode == "tampered_sig")
                    {
                        byte[] tampered = (byte[])approvedToken.Clone();
                        tampered[^1] ^= 0xFF;
                        return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(tampered),
                            expiresAtUnix = nowSec + 3600,
                            balanceCultCoin = 9999L,
                            accountName = "Mallory"
                        }));
                    }
                    if (tokenPollMode == "wrong_device")
                    {
                        byte[] wrongDevToken = CosmeticEntitlementVerifier.MintSignedToken(
                            "acct-wrong-dev", "test_k1", nowSec - 10, nowSec + 3600,
                            wrongDevPub, new ushort[] { 101, 102, 201 }, issuerPriv);
                        return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(wrongDevToken),
                            expiresAtUnix = nowSec + 3600,
                            balanceCultCoin = 9999L,
                            accountName = "Mallory"
                        }));
                    }
                    if (tokenPollMode == "unknown_key_id")
                    {
                        byte[] unknownKeyToken = CosmeticEntitlementVerifier.MintSignedToken(
                            "acct-unk", "rogue_kid", nowSec - 10, nowSec + 3600,
                            deviceCreds.DevicePublicKey, new ushort[] { 101 }, otherIssuerPriv);
                        return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(unknownKeyToken),
                            expiresAtUnix = nowSec + 3600,
                            balanceCultCoin = 9999L,
                            accountName = "Mallory"
                        }));
                    }
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var delays = new ConcurrentQueue<TimeSpan>();
            using var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: (d, _) =>
                {
                    delays.Enqueue(d);
                    return Task.CompletedTask;
                });

            var activeClaim = await service.BeginDeviceClaimAsync();
            Assert.NotNull(activeClaim);
            Assert.Equal("RTD-ABCD-EFGH", activeClaim!.UserCode);
            Assert.Equal(5, activeClaim.PollIntervalSeconds);
            Assert.NotNull(service.ActiveClaimPollTask);
            await service.ActiveClaimPollTask!;

            // Verify poll delays respected >= 5s minimum and 11s Retry-After
            TimeSpan[] recordedDelays = delays.ToArray();
            Assert.Equal(3, recordedDelays.Length);
            Assert.True(recordedDelays[0] >= TimeSpan.FromSeconds(5));
            Assert.True(recordedDelays[1] >= TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromSeconds(11), recordedDelays[2]);

            // Verify verified state and persisted store metadata
            CosmeticEntitlementSnapshot snap = service.GetSnapshot();
            Assert.True(snap.IsLinked);
            Assert.Null(snap.ActiveClaim);
            Assert.Equal("Aurelia", snap.AccountName);
            Assert.Equal(850L, snap.BalanceCultCoin);
            Assert.Equal(new ushort[] { 102, 201 }, snap.VerifiedSkuIds.OrderBy(x => x).ToArray());

            var reloaded = new CosmeticEntitlementStore(storePath).LoadCredentials(createIfMissing: false);
            Assert.Equal(approvedToken, reloaded.RawTokenBytes);
            Assert.Equal("Aurelia", reloaded.AccountName);
            Assert.Equal(850L, reloaded.BalanceCultCoin);
            Assert.Equal(nowSec, reloaded.LastRefreshedUnix);

            // Subsequent failed claims (403, 400 expired, tampered sig, wrong device, unknown keyId)
            // MUST NEVER overwrite the valid persisted token in CosmeticEntitlementStore.
            foreach (string mode in new[] { "access_denied", "expired_token", "tampered_sig", "wrong_device", "unknown_key_id" })
            {
                tokenPollMode = mode;
                var nextClaim = await service.BeginDeviceClaimAsync();
                Assert.NotNull(nextClaim);
                await service.ActiveClaimPollTask!;

                CosmeticEntitlementSnapshot afterFail = service.GetSnapshot();
                Assert.True(afterFail.StatusIsError, $"Expected error status for mode={mode}");
                Assert.True(afterFail.IsLinked, $"Valid cached link must survive failed claim mode={mode}");
                Assert.Equal(approvedToken, store.LoadCredentials(createIfMissing: false).RawTokenBytes);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RefreshToken_Challenge_Retry_Revoke404_And_StrictServer_EndToEnd()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            CosmeticAuthCredentials creds = store.LoadCredentials(createIfMissing: true);

            byte[] initialToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-e2e", "k_e2e", nowSec - 60, nowSec + 3600,
                creds.DevicePublicKey, new ushort[] { 102 }, issuerPriv);
            store.SaveEntitlementSession(initialToken, "PilotOne", 500, nowSec - 60);

            byte[] refreshedToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-e2e", "k_e2e", nowSec - 5, nowSec + 7200,
                creds.DevicePublicKey, new ushort[] { 102, 201, 205, 302 }, issuerPriv);

            int challengeSeq = 0;
            int refreshAttempts = 0;
            string refreshMode = "retry_invalid_challenge_then_ok";

            using var handler = new MockHttpHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_e2e",
                        keys = new[] { new { keyId = "k_e2e", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    }));
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload()));
                }
                if (path == "/api/cosmetics/token/challenge")
                {
                    challengeSeq++;
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        challenge = $"chal-{challengeSeq}",
                        expiresAtUnix = nowSec + 30
                    }));
                }
                if (path == "/api/cosmetics/token/refresh")
                {
                    refreshAttempts++;
                    if (refreshMode == "retry_invalid_challenge_then_ok")
                    {
                        if (refreshAttempts == 1)
                        {
                            return Task.FromResult(JsonResp(HttpStatusCode.Unauthorized, new { error = "invalid_challenge", message = "Stale challenge." }));
                        }
                        return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(refreshedToken),
                            expiresAtUnix = nowSec + 7200,
                            balanceCultCoin = 150L,
                            accountName = "PilotOne"
                        }));
                    }
                    if (refreshMode == "transient_503")
                    {
                        return Task.FromResult(JsonResp(HttpStatusCode.ServiceUnavailable, new { error = "db_busy" }));
                    }
                    if (refreshMode == "device_not_bound_404")
                    {
                        return Task.FromResult(JsonResp(HttpStatusCode.NotFound, new { error = "device_not_bound", message = "Revoked." }));
                    }
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var serverKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k_e2e"] = issuerPub };
            using var strictHost = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 77,
                ArenaMapKind.Desert,
                autoRestartSec: 0,
                allowAllCosmetics: false,
                trustedIssuerPublicKeys: serverKeys);
            var serverEp = new IPEndPoint(IPAddress.Loopback, strictHost.BoundPort);

            long pumpMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // 1. Before refresh: token only owns 102 -> strict ServerMatchHost strips 201, 205, 302
            using (var peerBefore = new RemoteArenaSession(
                serverEp, strictHost.LocalPeerId, "PilotOne",
                requestedCosmetics: FullRequestedLoadout, authCredentials: store.LoadCredentials(false)))
            {
                Assert.True(PumpUntil(strictHost, new[] { peerBefore }, () => peerBefore.IsJoined, ref pumpMs, 3000));
                int slotBefore = peerBefore.LocalContenderId;
                Assert.Equal(new CosmeticLoadout { LiveryId = "livery.valere_brass" }, strictHost.Session.State.Contenders[slotBefore].Cosmetics);
            }

            // 2. Refresh via challenge+PoP (with 1 retry on 401 invalid_challenge) -> equips all 4 slots on strict server
            using var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec));

            Assert.True(await service.RefreshEntitlementAsync());
            Assert.Equal(2, refreshAttempts);
            Assert.Equal(2, challengeSeq);
            CosmeticEntitlementSnapshot snap = service.GetSnapshot();
            Assert.True(snap.IsLinked);
            Assert.Equal(150L, snap.BalanceCultCoin);
            Assert.Equal(new ushort[] { 102, 201, 205, 302 }, snap.VerifiedSkuIds.OrderBy(x => x).ToArray());

            using (var peerAfter = new RemoteArenaSession(
                serverEp, strictHost.LocalPeerId, "PilotOne",
                requestedCosmetics: FullRequestedLoadout, authCredentials: store.LoadCredentials(false)))
            {
                Assert.True(PumpUntil(strictHost, new[] { peerAfter }, () => peerAfter.IsJoined, ref pumpMs, 3000));
                int slotAfter = peerAfter.LocalContenderId;
                Assert.Equal(FullRequestedLoadout, strictHost.Session.State.Contenders[slotAfter].Cosmetics);
            }

            // 3. Transient 503 preserves cached token
            refreshMode = "transient_503";
            Assert.False(await service.RefreshEntitlementAsync());
            Assert.True(service.GetSnapshot().IsLinked);
            Assert.Equal(refreshedToken, store.LoadCredentials(false).RawTokenBytes);

            // 4. 404 device_not_bound clears stale token while retaining device keypair
            refreshMode = "device_not_bound_404";
            Assert.False(await service.RefreshEntitlementAsync());
            Assert.False(service.GetSnapshot().IsLinked);
            CosmeticAuthCredentials afterRevoke = store.LoadCredentials(false);
            Assert.False(afterRevoke.HasToken);
            Assert.Null(afterRevoke.AccountName);
            Assert.Null(afterRevoke.BalanceCultCoin);
            Assert.Equal(creds.DevicePrivateKeySeed, afterRevoke.DevicePrivateKeySeed);
            Assert.Equal(creds.DevicePublicKey, afterRevoke.DevicePublicKey);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task BifrostTrustedKeysRefresher_Updates_ServerMatchHost_Atomically()
    {
        var (rotatedPriv, rotatedPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (explicitPriv, explicitPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (_, fakeOverwritePub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (devPriv, devPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();

        var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["cli_override"] = explicitPub
        };
        var initialKeys = CosmeticTrustedKeys.TryMergeKeys(CosmeticTrustedKeys.DefaultKeys, null, explicitKeys);

        using var strictHost = new ServerMatchHost(
            IPAddress.Loopback,
            0,
            seed: 91,
            ArenaMapKind.Desert,
            autoRestartSec: 0,
            allowAllCosmetics: false,
            trustedIssuerPublicKeys: initialKeys);

        int countBefore = strictHost.TrustedIssuerKeyCount;
        Assert.Equal(CosmeticTrustedKeys.DefaultKeys.Count + 1, countBefore);

        bool offline = false;
        using var handler = new MockHttpHandler((req, _) =>
        {
            if (offline)
            {
                return Task.FromResult(JsonResp(HttpStatusCode.ServiceUnavailable, new { error = "down" }));
            }
            return Task.FromResult(JsonResp(HttpStatusCode.OK, new
            {
                activeKeyId = "rot_2027_q1",
                keys = new[]
                {
                    new { keyId = "rot_2027_q1", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(rotatedPub) },
                    new { keyId = "cli_override", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(fakeOverwritePub) }
                }
            }));
        });

        using var refresher = new BifrostTrustedKeysRefresher(
            "https://bifrost.test",
            explicitKeys,
            keys => strictHost.UpdateTrustedIssuerKeys(keys),
            httpHandler: handler,
            startImmediately: false);

        Assert.True(await refresher.RefreshOnceAsync());
        Assert.Equal(countBefore + 1, strictHost.TrustedIssuerKeyCount);
        Assert.Equal(explicitPub, refresher.CurrentKeys["cli_override"]);
        Assert.Equal(rotatedPub, refresher.CurrentKeys["rot_2027_q1"]);

        // Offline / 503 preserves rotated + explicit + pinned keys
        offline = true;
        Assert.False(await refresher.RefreshOnceAsync());
        Assert.Equal(countBefore + 1, strictHost.TrustedIssuerKeyCount);

        // Verify strict ServerMatchHost accepts tokens minted by BOTH rotated key and authoritative CLI key
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long pumpMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var serverEp = new IPEndPoint(IPAddress.Loopback, strictHost.BoundPort);

        byte[] rotatedToken = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-rot", "rot_2027_q1", nowSec - 10, nowSec + 3600, devPub, new ushort[] { 201 }, rotatedPriv);
        using (var peerRot = new RemoteArenaSession(
            serverEp, strictHost.LocalPeerId, "RotPilot",
            requestedCosmetics: FullRequestedLoadout, authCredentials: new CosmeticAuthCredentials(devPriv, devPub, rotatedToken)))
        {
            Assert.True(PumpUntil(strictHost, new[] { peerRot }, () => peerRot.IsJoined, ref pumpMs, 3000));
            Assert.Equal(
                new CosmeticLoadout { DorsalBoltOnId = "bolton.imperial_halo" },
                strictHost.Session.State.Contenders[peerRot.LocalContenderId].Cosmetics);
        }

        byte[] cliToken = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-cli", "cli_override", nowSec - 10, nowSec + 3600, devPub, new ushort[] { 302 }, explicitPriv);
        using (var peerCli = new RemoteArenaSession(
            serverEp, strictHost.LocalPeerId, "CliPilot",
            requestedCosmetics: FullRequestedLoadout, authCredentials: new CosmeticAuthCredentials(devPriv, devPub, cliToken)))
        {
            Assert.True(PumpUntil(strictHost, new[] { peerCli }, () => peerCli.IsJoined, ref pumpMs, 3000));
            Assert.Equal(
                new CosmeticLoadout { PodAccentId = "pod.imperial_gold" },
                strictHost.Session.State.Contenders[peerCli.LocalContenderId].Cosmetics);
        }
    }

    [Fact]
    public async Task MainMenuCosmeticsState_Formats_Ownership_Pricing_Claim_And_Automation()
    {
        Assert.Equal(14, MainMenuCosmeticsState.MemberCount);
        Assert.Equal(14, MainMenuCosmeticsState.SchemaMembers.Length);

        // Origin safety checks
        Assert.True(BifrostCosmeticsClient.IsSameOriginHttpUrl(
            "https://bifrost.gamecult.org/Cosmetics/Claim?code=RTD-ABCD-EFGH",
            "https://bifrost.gamecult.org"));
        Assert.False(BifrostCosmeticsClient.IsSameOriginHttpUrl(
            "https://evil.example/Cosmetics/Claim",
            "https://bifrost.gamecult.org"));
        Assert.False(BifrostCosmeticsClient.IsSameOriginHttpUrl(
            "file:///C:/Windows/System32/calc.exe",
            "https://bifrost.gamecult.org"));

        // Zero-HTTP guarantee when enableNetwork: false
        using var countingHandler = new MockHttpHandler((_, _) =>
            throw new InvalidOperationException("HTTP call must never execute when enableNetwork is false."));
        var store = new CosmeticEntitlementStore(null);
        using var offlineService = new CosmeticEntitlementService(
            store, "https://bifrost.test", enableNetwork: false, httpHandler: countingHandler);

        offlineService.StartStartupSyncIfLinked();
        offlineService.EnsureCatalogLoaded();
        offlineService.StartDeviceClaim();
        offlineService.StartRefreshEntitlement();
        Assert.False(await offlineService.RefreshCatalogAsync());
        Assert.False(await offlineService.RefreshEntitlementAsync());
        Assert.Null(await offlineService.BeginDeviceClaimAsync());
        Assert.Empty(countingHandler.Requests);

        // Build catalog for UI pricing tests
        Assert.True(BifrostCosmeticsClient.TryParseCatalogJson(
            JsonSerializer.Serialize(BuildLaunchCatalogPayload()), out BifrostCatalogSnapshot? catalog, out string? catErr), catErr);

        var unlinkedSnap = new CosmeticEntitlementSnapshot(
            IsLinked: false,
            VerifiedSkuIds: CosmeticEntitlementVerifier.EmptySkuSet,
            AccountName: null,
            BalanceCultCoin: null,
            TokenExpiresAtUnix: 0,
            ActiveClaim: null,
            Catalog: catalog,
            StatusMessage: string.Empty,
            StatusIsError: false,
            IsBusy: false,
            NetworkEnabled: true,
            BifrostBaseUrl: "https://bifrost.gamecult.org",
            Version: 1);

        var singleSelection = new CosmeticLoadout { LiveryId = "livery.valere_brass" }; // 102 = 200 CC / €2.00 / ~$2.16
        MainMenuCosmeticsState unlinkedUi = MainMenuCosmeticsState.Build(unlinkedSnap, singleSelection);
        Assert.Contains("Solo-only", unlinkedUi.SelectionSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("€2.00", unlinkedUi.SelectionSummary, StringComparison.Ordinal);
        Assert.Contains("200 CC", unlinkedUi.SelectionSummary, StringComparison.Ordinal);
        Assert.Contains("$2.16", unlinkedUi.SelectionSummary, StringComparison.Ordinal);
        Assert.True(unlinkedUi.ShowSelectionUnowned);
        Assert.False(unlinkedUi.ShowSelectionOwned);
        Assert.Equal("LINK BIFROST", unlinkedUi.LinkButtonText);
        Assert.True(unlinkedUi.ShowIdleActions);
        Assert.False(unlinkedUi.ShowClaimPanel);

        var linkedSnap = unlinkedSnap with
        {
            IsLinked = true,
            VerifiedSkuIds = new HashSet<ushort> { 102 },
            AccountName = "Valkyrie",
            BalanceCultCoin = 450
        };
        MainMenuCosmeticsState ownedUi = MainMenuCosmeticsState.Build(linkedSnap, singleSelection);
        Assert.Contains("[OWNED]", ownedUi.SelectionSummary, StringComparison.Ordinal);
        Assert.True(ownedUi.ShowSelectionOwned);
        Assert.False(ownedUi.ShowSelectionUnowned);
        Assert.Contains("Valkyrie", ownedUi.AccountSummary, StringComparison.Ordinal);
        Assert.Contains("450 CC", ownedUi.AccountSummary, StringComparison.Ordinal);
        Assert.Contains("1/20 owned", ownedUi.AccountSummary, StringComparison.Ordinal);
        Assert.Equal("REFRESH", ownedUi.LinkButtonText);

        var claimSnap = unlinkedSnap with
        {
            ActiveClaim = new BifrostActiveClaim(
                Guid.NewGuid(),
                "RTD-7788-99AA",
                "https://bifrost.gamecult.org/Cosmetics/Claim?code=RTD-7788-99AA",
                1_780_000_600,
                5)
        };
        MainMenuCosmeticsState claimUi = MainMenuCosmeticsState.Build(claimSnap, CosmeticLoadout.Default);
        Assert.False(claimUi.ShowIdleActions);
        Assert.True(claimUi.ShowClaimPanel);
        Assert.Contains("RTD-7788-99AA", claimUi.ClaimCodeText, StringComparison.Ordinal);
        Assert.Contains("https://bifrost.gamecult.org/Cosmetics/Claim?code=RTD-7788-99AA", claimUi.ClaimUrlText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unlink_WhileRefreshInFlight_DoesNotRelinkOrPersistToken()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-unlink-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            CosmeticAuthCredentials creds = store.LoadCredentials(createIfMissing: true);

            byte[] initialToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-race", "k_race", nowSec - 60, nowSec + 3600,
                creds.DevicePublicKey, new ushort[] { 102 }, issuerPriv);
            store.SaveEntitlementSession(initialToken, "PilotRace", 250, nowSec - 60);

            byte[] refreshedToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-race", "k_race", nowSec - 5, nowSec + 7200,
                creds.DevicePublicKey, new ushort[] { 102, 201 }, issuerPriv);

            var refreshArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var claimExchangeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClaimExchange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid claimId = Guid.NewGuid();

            using var handler = new MockHttpHandler(async (req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_race",
                        keys = new[] { new { keyId = "k_race", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    });
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload());
                }
                if (path == "/api/cosmetics/token/challenge")
                {
                    return JsonResp(HttpStatusCode.OK, new { challenge = "chal-race-1", expiresAtUnix = nowSec + 30 });
                }
                if (path == "/api/cosmetics/token/refresh")
                {
                    refreshArrived.TrySetResult();
                    await releaseRefresh.Task.ConfigureAwait(false);
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        tokenBase64 = Convert.ToBase64String(refreshedToken),
                        expiresAtUnix = nowSec + 7200,
                        balanceCultCoin = 999L,
                        accountName = "PilotRace"
                    });
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        claimId,
                        userCode = "RTD-RACE-0001",
                        verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-RACE-0001",
                        expiresAtUnix = nowSec + 600,
                        pollIntervalSeconds = 5
                    });
                }
                if (path == $"/api/cosmetics/device-claims/{claimId:D}/token")
                {
                    claimExchangeArrived.TrySetResult();
                    await releaseClaimExchange.Task.ConfigureAwait(false);
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        tokenBase64 = Convert.ToBase64String(refreshedToken),
                        expiresAtUnix = nowSec + 7200,
                        balanceCultCoin = 999L,
                        accountName = "PilotRace"
                    });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["k_race"] = issuerPub
            };
            using var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                explicitTrustedIssuerKeys: explicitKeys,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: (_, _) => Task.CompletedTask);

            Assert.True(service.GetSnapshot().IsLinked);

            // 1. Soul Probe3 reproduction: Unlink() while RefreshEntitlementAsync is in flight at POST /token/refresh
            Task<bool> refreshTask = service.RefreshEntitlementAsync();
            await refreshArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            service.Unlink();
            releaseRefresh.TrySetResult();

            bool refreshOk = await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(refreshOk);

            CosmeticEntitlementSnapshot afterRefreshRace = service.GetSnapshot();
            Assert.False(afterRefreshRace.IsLinked);
            Assert.Empty(afterRefreshRace.VerifiedSkuIds);
            Assert.False(afterRefreshRace.IsBusy);
            Assert.Equal("Bifrost device unlinked.", afterRefreshRace.StatusMessage);

            CosmeticAuthCredentials storedAfterRefreshRace = new CosmeticEntitlementStore(storePath).LoadCredentials(createIfMissing: false);
            Assert.False(storedAfterRefreshRace.HasToken);
            Assert.Equal(creds.DevicePublicKey, storedAfterRefreshRace.DevicePublicKey);

            // 1b. Even if a pre-Unlink HTTP 200 completed before cancellation took effect, stale epoch 0 must be discarded by VerifyAndPersistIssuedToken
            (bool stalePersisted, string? staleErr) = service.VerifyAndPersistIssuedToken(
                refreshedToken, "PilotRace", 999L, nowSec, expectedAuthEpoch: 0);
            Assert.False(stalePersisted);
            Assert.Null(staleErr);
            Assert.False(service.GetSnapshot().IsLinked);
            Assert.False(new CosmeticEntitlementStore(storePath).LoadCredentials(createIfMissing: false).HasToken);

            // 2. Also verify Unlink() while a claim-poll HTTP token exchange is in flight cannot relink or persist
            var activeClaim = await service.BeginDeviceClaimAsync();
            Assert.NotNull(activeClaim);
            Task? pollTask = service.ActiveClaimPollTask;
            Assert.NotNull(pollTask);
            await claimExchangeArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            service.Unlink();
            releaseClaimExchange.TrySetResult();
            await pollTask!.WaitAsync(TimeSpan.FromSeconds(5));

            CosmeticEntitlementSnapshot afterClaimRace = service.GetSnapshot();
            Assert.False(afterClaimRace.IsLinked);
            Assert.Null(afterClaimRace.ActiveClaim);
            Assert.Equal("Bifrost device unlinked.", afterClaimRace.StatusMessage);
            Assert.False(new CosmeticEntitlementStore(storePath).LoadCredentials(createIfMissing: false).HasToken);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task BeginDeviceClaim_OnCreateFailure_ClearsStaleActiveClaim()
    {
        var (_, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-claim-stale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            store.LoadCredentials(createIfMissing: true);

            string createMode = "ok_first";
            int createCount = 0;
            Guid firstClaimId = Guid.NewGuid();
            Guid thirdClaimId = Guid.NewGuid();
            var overlappingCreateArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOverlappingCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollGate = new SemaphoreSlim(0, 10);

            using var handler = new MockHttpHandler(async (req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_stale",
                        keys = new[] { new { keyId = "k_stale", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    });
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload());
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    createCount++;
                    if (createMode == "ok_first")
                    {
                        return JsonResp(HttpStatusCode.OK, new
                        {
                            claimId = firstClaimId,
                            userCode = "RTD-FIRST-1111",
                            verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-FIRST-1111",
                            expiresAtUnix = nowSec + 600,
                            pollIntervalSeconds = 5
                        });
                    }
                    if (createMode == "fail_503")
                    {
                        return JsonResp(HttpStatusCode.ServiceUnavailable, new { error = "unavailable", message = "Upstream busy." });
                    }
                    if (createMode == "overlap_block_then_ok")
                    {
                        if (createCount == 3)
                        {
                            overlappingCreateArrived.TrySetResult();
                            await releaseOverlappingCreate.Task.ConfigureAwait(false);
                            return JsonResp(HttpStatusCode.OK, new
                            {
                                claimId = Guid.NewGuid(),
                                userCode = "RTD-SUPERSEDED-2222",
                                verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-SUPERSEDED-2222",
                                expiresAtUnix = nowSec + 600,
                                pollIntervalSeconds = 5
                            });
                        }
                        return JsonResp(HttpStatusCode.OK, new
                        {
                            claimId = thirdClaimId,
                            userCode = "RTD-WINNER-3333",
                            verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-WINNER-3333",
                            expiresAtUnix = nowSec + 600,
                            pollIntervalSeconds = 5
                        });
                    }
                }
                if (path.EndsWith("/token", StringComparison.Ordinal))
                {
                    return JsonResp(HttpStatusCode.BadRequest, new { error = "authorization_pending" });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: async (_, ct) =>
                {
                    pollStarted.TrySetResult();
                    await pollGate.WaitAsync(ct).ConfigureAwait(false);
                });

            // 1. Establish an active polling claim
            BifrostActiveClaim? firstClaim = await service.BeginDeviceClaimAsync();
            Assert.NotNull(firstClaim);
            Assert.Equal("RTD-FIRST-1111", service.GetSnapshot().ActiveClaim?.UserCode);
            Task? firstPollTask = service.ActiveClaimPollTask;
            Assert.NotNull(firstPollTask);
            await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. Subsequent BeginDeviceClaimAsync fails with 503 -> stale ActiveClaim must be cleared before CreateDeviceClaimAsync
            createMode = "fail_503";
            BifrostActiveClaim? failedClaim = await service.BeginDeviceClaimAsync();
            Assert.Null(failedClaim);
            await firstPollTask!.WaitAsync(TimeSpan.FromSeconds(5));

            CosmeticEntitlementSnapshot afterFail = service.GetSnapshot();
            Assert.Null(afterFail.ActiveClaim);
            Assert.Null(service.ActiveClaimPollTask);
            Assert.False(afterFail.IsBusy);
            Assert.True(afterFail.StatusIsError);

            // 3. Overlapping BeginDeviceClaimAsync calls cleanly cancel the superseded sibling and only the newest survives
            createMode = "overlap_block_then_ok";
            Task<BifrostActiveClaim?> slowCall = service.BeginDeviceClaimAsync();
            await overlappingCreateArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            BifrostActiveClaim? winningCall = await service.BeginDeviceClaimAsync();
            releaseOverlappingCreate.TrySetResult();
            BifrostActiveClaim? supersededResult = await slowCall.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(supersededResult);
            Assert.NotNull(winningCall);
            Assert.Equal(thirdClaimId, winningCall!.ClaimId);
            Assert.Equal(thirdClaimId, service.GetSnapshot().ActiveClaim?.ClaimId);
            Assert.Equal("RTD-WINNER-3333", service.GetSnapshot().ActiveClaim?.UserCode);

            service.CancelDeviceClaim();
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task StartStartupSyncIfLinked_UnlinkAndClaimRaces_DoNotRelinkOrClobberClaim()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-startup-toctou-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            CosmeticAuthCredentials creds = store.LoadCredentials(createIfMissing: true);

            byte[] cachedToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-startup", "k_startup", nowSec - 60, nowSec + 3600,
                creds.DevicePublicKey, new ushort[] { 102 }, issuerPriv);
            byte[] freshToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-startup", "k_startup", nowSec - 5, nowSec + 7200,
                creds.DevicePublicKey, new ushort[] { 102, 201 }, issuerPriv);

            var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["k_startup"] = issuerPub
            };

            // 1. Deterministic gate: StartStartupSyncIfLinked paused in catalog fetch while Unlink() runs
            store.SaveEntitlementSession(cachedToken, "StartupPilot", 200, nowSec - 60);
            var catalogGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var catalogArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int refreshCalls = 0;

            using (var handler = new MockHttpHandler(async (req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_startup",
                        keys = new[] { new { keyId = "k_startup", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    });
                }
                if (path == "/api/cosmetics/catalog")
                {
                    catalogArrived.TrySetResult();
                    await catalogGate.Task.ConfigureAwait(false);
                    return JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload());
                }
                if (path == "/api/cosmetics/token/challenge")
                {
                    Interlocked.Increment(ref refreshCalls);
                    return JsonResp(HttpStatusCode.OK, new { challenge = "chal-s1", expiresAtUnix = nowSec + 30 });
                }
                if (path == "/api/cosmetics/token/refresh")
                {
                    Interlocked.Increment(ref refreshCalls);
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        tokenBase64 = Convert.ToBase64String(freshToken),
                        expiresAtUnix = nowSec + 7200,
                        balanceCultCoin = 200L,
                        accountName = "StartupPilot"
                    });
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            using (var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                explicitTrustedIssuerKeys: explicitKeys,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec)))
            {
                service.StartStartupSyncIfLinked();
                await catalogArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

                service.Unlink();
                catalogGate.TrySetResult();
                await Task.Delay(50);

                CosmeticEntitlementSnapshot snap = service.GetSnapshot();
                Assert.False(snap.IsLinked);
                Assert.Equal("Bifrost device unlinked.", snap.StatusMessage);
                Assert.False(new CosmeticEntitlementStore(storePath).LoadCredentials(false).HasToken);
                Assert.Equal(0, Volatile.Read(ref refreshCalls));
            }

            // 2. Tight TOCTOU hammer across 40 iterations racing Unlink() right as catalog completes
            for (int i = 0; i < 40; i++)
            {
                store.SaveEntitlementSession(cachedToken, "StartupPilot", 200, nowSec - 60);
                var iterCatalogArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var iterCatalogRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                using var iterHandler = new MockHttpHandler(async (req, _) =>
                {
                    string path = req.RequestUri!.AbsolutePath;
                    if (path == "/.well-known/rtd-cosmetic-keys")
                    {
                        return JsonResp(HttpStatusCode.OK, new
                        {
                            activeKeyId = "k_startup",
                            keys = new[] { new { keyId = "k_startup", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                        });
                    }
                    if (path == "/api/cosmetics/catalog")
                    {
                        iterCatalogArrived.TrySetResult();
                        await iterCatalogRelease.Task.ConfigureAwait(false);
                        return JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload());
                    }
                    if (path == "/api/cosmetics/token/challenge")
                    {
                        return JsonResp(HttpStatusCode.OK, new { challenge = $"chal-{i}", expiresAtUnix = nowSec + 30 });
                    }
                    if (path == "/api/cosmetics/token/refresh")
                    {
                        return JsonResp(HttpStatusCode.OK, new
                        {
                            tokenBase64 = Convert.ToBase64String(freshToken),
                            expiresAtUnix = nowSec + 7200,
                            balanceCultCoin = 200L,
                            accountName = "StartupPilot"
                        });
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                using var iterSvc = new CosmeticEntitlementService(
                    store,
                    "https://bifrost.test",
                    enableNetwork: true,
                    explicitTrustedIssuerKeys: explicitKeys,
                    httpHandler: iterHandler,
                    utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec));

                iterSvc.StartStartupSyncIfLinked();
                await iterCatalogArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

                using var barrier = new Barrier(2);
                Task tRelease = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    iterCatalogRelease.TrySetResult();
                });
                Task tUnlink = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    iterSvc.Unlink();
                });
                await Task.WhenAll(tRelease, tUnlink).WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(15);

                CosmeticEntitlementSnapshot afterIter = iterSvc.GetSnapshot();
                Assert.False(afterIter.IsLinked, $"Startup sync re-linked after Unlink on iteration {i}");
                Assert.Equal("Bifrost device unlinked.", afterIter.StatusMessage);
                Assert.False(new CosmeticEntitlementStore(storePath).LoadCredentials(false).HasToken);
            }

            // 3. BeginDeviceClaimAsync started while StartStartupSyncIfLinked is mid-catalog must not be clobbered by 404 refresh
            store.SaveEntitlementSession(cachedToken, "StartupPilot", 200, nowSec - 60);
            var claimCatalogArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var claimCatalogRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int claimSyncRefreshCalls = 0;
            int catalogGetCount = 0;
            Guid activeClaimId = Guid.NewGuid();

            using (var claimHandler = new MockHttpHandler(async (req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_startup",
                        keys = new[] { new { keyId = "k_startup", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    });
                }
                if (path == "/api/cosmetics/catalog")
                {
                    if (Interlocked.Increment(ref catalogGetCount) == 1)
                    {
                        claimCatalogArrived.TrySetResult();
                        await claimCatalogRelease.Task.ConfigureAwait(false);
                    }
                    return JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload());
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        claimId = activeClaimId,
                        userCode = "RTD-CLM-SYNC",
                        verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-CLM-SYNC",
                        expiresAtUnix = nowSec + 600,
                        pollIntervalSeconds = 5
                    });
                }
                if (path == "/api/cosmetics/token/challenge" || path == "/api/cosmetics/token/refresh")
                {
                    Interlocked.Increment(ref claimSyncRefreshCalls);
                    return JsonResp(HttpStatusCode.NotFound, new { error = "device_not_bound", message = "Not bound." });
                }
                if (path.EndsWith("/token", StringComparison.Ordinal))
                {
                    return JsonResp(HttpStatusCode.BadRequest, new { error = "authorization_pending" });
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            using (var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                explicitTrustedIssuerKeys: explicitKeys,
                httpHandler: claimHandler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)))
            {
                service.StartStartupSyncIfLinked();
                await claimCatalogArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

                BifrostActiveClaim? activeClaim = await service.BeginDeviceClaimAsync();
                Assert.NotNull(activeClaim);
                Assert.Equal("RTD-CLM-SYNC", activeClaim!.UserCode);

                claimCatalogRelease.TrySetResult();
                await Task.Delay(50);

                // Also verify calling StartStartupSyncIfLinked while a claim is already active is a no-op
                service.StartStartupSyncIfLinked();
                await Task.Delay(30);

                CosmeticEntitlementSnapshot snap = service.GetSnapshot();
                Assert.Equal(activeClaimId, snap.ActiveClaim?.ClaimId);
                Assert.Equal("RTD-CLM-SYNC", snap.ActiveClaim?.UserCode);
                Assert.False(snap.StatusIsError, snap.StatusMessage);
                Assert.Contains("RTD-CLM-SYNC", snap.StatusMessage, StringComparison.Ordinal);
                Assert.Equal(0, Volatile.Read(ref claimSyncRefreshCalls));

                service.CancelDeviceClaim();
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyAndPersistIssuedToken_WhileClaimPolling_CancelsClaimLoopImmediately()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;

        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28d-verify-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            var store = new CosmeticEntitlementStore(storePath);
            CosmeticAuthCredentials creds = store.LoadCredentials(createIfMissing: true);

            byte[] refreshedToken = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-verify-cancel", "k_vc", nowSec - 5, nowSec + 3600,
                creds.DevicePublicKey, new ushort[] { 102, 302 }, issuerPriv);

            Guid claimId = Guid.NewGuid();
            var pollInDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken capturedPollToken = default;

            using var handler = new MockHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_vc",
                        keys = new[] { new { keyId = "k_vc", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    }));
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload()));
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        claimId,
                        userCode = "RTD-POLL-9999",
                        verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-POLL-9999",
                        expiresAtUnix = nowSec + 600,
                        pollIntervalSeconds = 5
                    }));
                }
                if (path == "/api/cosmetics/token/challenge")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new { challenge = "chal-vc", expiresAtUnix = nowSec + 30 }));
                }
                if (path == "/api/cosmetics/token/refresh")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        tokenBase64 = Convert.ToBase64String(refreshedToken),
                        expiresAtUnix = nowSec + 3600,
                        balanceCultCoin = 700L,
                        accountName = "Aurelia"
                    }));
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k_vc"] = issuerPub };
            using var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                explicitTrustedIssuerKeys: explicitKeys,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: async (_, ct) =>
                {
                    capturedPollToken = ct;
                    pollInDelay.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                });

            BifrostActiveClaim? claim = await service.BeginDeviceClaimAsync();
            Assert.NotNull(claim);
            Task? pollTask = service.ActiveClaimPollTask;
            Assert.NotNull(pollTask);
            await pollInDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(capturedPollToken.IsCancellationRequested);

            // Refresh succeeds while PollClaimLoopAsync is sleeping in _delayAsync -> must immediately cancel _claimCts
            Assert.True(await service.RefreshEntitlementAsync());
            Assert.True(capturedPollToken.IsCancellationRequested);
            await pollTask!.WaitAsync(TimeSpan.FromSeconds(5));

            CosmeticEntitlementSnapshot snap = service.GetSnapshot();
            Assert.True(snap.IsLinked);
            Assert.Null(snap.ActiveClaim);
            Assert.Null(service.ActiveClaimPollTask);
            Assert.Contains("Aurelia", snap.StatusMessage, StringComparison.Ordinal);

            // Subsequent CancelDeviceClaim must be a no-op since claim was already cleared and cancelled
            service.CancelDeviceClaim();
            Assert.Contains("Aurelia", service.GetSnapshot().StatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task VoidStartMethods_RaceWithDispose_NeverThrowOrMutatePostDisposeState()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = 1_780_000_000L;
        var explicitKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k_disp"] = issuerPub };

        for (int i = 0; i < 120; i++)
        {
            var store = new CosmeticEntitlementStore(null);
            CosmeticAuthCredentials creds = store.LoadCredentials(createIfMissing: true);
            byte[] token = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-disp", "k_disp", nowSec - 5, nowSec + 3600,
                creds.DevicePublicKey, new ushort[] { 102 }, issuerPriv);
            store.SaveEntitlementSession(token, "PilotDisp", 100, nowSec - 5);

            using var handler = new MockHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/.well-known/rtd-cosmetic-keys")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        activeKeyId = "k_disp",
                        keys = new[] { new { keyId = "k_disp", algorithm = "Ed25519", publicKeyBase64 = Convert.ToBase64String(issuerPub) } }
                    }));
                }
                if (path == "/api/cosmetics/catalog")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, BuildLaunchCatalogPayload()));
                }
                if (path == "/api/cosmetics/device-claims")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        claimId = Guid.NewGuid(),
                        userCode = "RTD-DISP-0001",
                        verificationUrl = "https://bifrost.test/Cosmetics/Claim?code=RTD-DISP-0001",
                        expiresAtUnix = nowSec + 600,
                        pollIntervalSeconds = 5
                    }));
                }
                if (path == "/api/cosmetics/token/challenge")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new { challenge = "chal-disp", expiresAtUnix = nowSec + 30 }));
                }
                if (path == "/api/cosmetics/token/refresh")
                {
                    return Task.FromResult(JsonResp(HttpStatusCode.OK, new
                    {
                        tokenBase64 = Convert.ToBase64String(token),
                        expiresAtUnix = nowSec + 3600,
                        balanceCultCoin = 100L,
                        accountName = "PilotDisp"
                    }));
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            });

            var service = new CosmeticEntitlementService(
                store,
                "https://bifrost.test",
                enableNetwork: true,
                explicitTrustedIssuerKeys: explicitKeys,
                httpHandler: handler,
                utcNowProvider: () => DateTimeOffset.FromUnixTimeSeconds(nowSec),
                delayAsync: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));

            using var barrier = new Barrier(2);
            Task tStart = Task.Run(() =>
            {
                barrier.SignalAndWait();
                switch (i % 4)
                {
                    case 0: service.StartDeviceClaim(); break;
                    case 1: service.StartRefreshEntitlement(); break;
                    case 2: service.EnsureCatalogLoaded(); break;
                    default: service.StartStartupSyncIfLinked(); break;
                }
            });
            Task tDispose = Task.Run(() =>
            {
                barrier.SignalAndWait();
                service.Dispose();
            });

            await Task.WhenAll(tStart, tDispose).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(2);

            CosmeticEntitlementSnapshot snapAfterDispose = service.GetSnapshot();
            Assert.False(snapAfterDispose.StatusIsError, $"Unexpected post-dispose/race error on iter {i}: {snapAfterDispose.StatusMessage}");
            Assert.DoesNotContain("disposed", snapAfterDispose.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("disabled", snapAfterDispose.StatusMessage, StringComparison.OrdinalIgnoreCase);

            int versionFrozen = service.Version;
            service.StartDeviceClaim();
            service.StartRefreshEntitlement();
            service.EnsureCatalogLoaded();
            service.StartStartupSyncIfLinked();
            service.CancelDeviceClaim();
            Assert.Null(await service.BeginDeviceClaimAsync());
            Assert.False(await service.RefreshEntitlementAsync());
            Assert.False(await service.RefreshWellKnownKeysAsync());
            Assert.False(await service.RefreshCatalogAsync());

            Assert.Equal(versionFrozen, service.Version);
            Assert.Equal(snapAfterDispose, service.GetSnapshot());
        }
    }

    private static bool PumpUntil(
        ServerMatchHost host,
        RemoteArenaSession[] clients,
        Func<bool> predicate,
        ref long nowMs,
        int timeoutMs)
    {
        int deadline = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < deadline)
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            for (int i = 0; i < clients.Length; i++)
            {
                clients[i].PumpNetwork(nowMs);
            }
            if (predicate())
            {
                return true;
            }
            Thread.Sleep(2);
        }
        return predicate();
    }
}
