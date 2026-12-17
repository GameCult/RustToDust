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
