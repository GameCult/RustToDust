using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

public sealed class CosmeticEntitlementNetTests
{
    private static readonly CosmeticLoadout FullRequestedLoadout = new()
    {
        LiveryId = "livery.valere_brass",        // 102
        DorsalBoltOnId = "bolton.imperial_halo", // 201
        ShoulderBoltOnId = "bolton.pauldron_vanes", // 205
        PodAccentId = "pod.imperial_gold"        // 302
    };

    [Fact]
    public void PackWire_And_UnpackWire_RoundTripAndRejectInvalidOrCrossSlotIds()
    {
        Assert.Equal(0UL, CosmeticCatalog.PackWire(null));
        Assert.Equal(0UL, CosmeticCatalog.PackWire(CosmeticLoadout.Default));
        Assert.Equal(CosmeticLoadout.Default, CosmeticCatalog.UnpackWire(0UL));

        ulong packed = CosmeticCatalog.PackWire(FullRequestedLoadout);
        Assert.NotEqual(0UL, packed);
        Assert.Equal((ushort)102, (ushort)(packed & 0xFFFFUL));
        Assert.Equal((ushort)201, (ushort)((packed >> 16) & 0xFFFFUL));
        Assert.Equal((ushort)205, (ushort)((packed >> 32) & 0xFFFFUL));
        Assert.Equal((ushort)302, (ushort)((packed >> 48) & 0xFFFFUL));

        CosmeticLoadout unpacked = CosmeticCatalog.UnpackWire(packed);
        Assert.Equal(FullRequestedLoadout, unpacked);

        // Cross-slot short IDs (e.g. dorsal 201 in livery slot, unknown 9999 in pod slot) must drop silently
        ulong bogusPacked = 201UL | (205UL << 16) | (102UL << 32) | (9999UL << 48);
        Assert.Equal(CosmeticLoadout.Default, CosmeticCatalog.UnpackWire(bogusPacked));

        // Partial valid + bogus drops only the bogus slots
        ulong mixedPacked = 102UL | (9998UL << 16) | (205UL << 32) | (101UL << 48);
        CosmeticLoadout mixed = CosmeticCatalog.UnpackWire(mixedPacked);
        Assert.Equal("livery.valere_brass", mixed.LiveryId);
        Assert.Equal(string.Empty, mixed.DorsalBoltOnId);
        Assert.Equal("bolton.pauldron_vanes", mixed.ShoulderBoltOnId);
        Assert.Equal(string.Empty, mixed.PodAccentId);
    }

    [Fact]
    public void Ed25519CanonicalToken_MultiKeyRotation_AndMutationRejection()
    {
        var (issuer1Priv, issuer1Pub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (issuer2Priv, issuer2Pub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (devicePriv, devicePub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (wrongDevicePriv, _) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();

        byte[] hmacKey = RandomNumberGenerator.GetBytes(CosmeticEntitlementVerifier.ChallengeHmacKeyLength);
        const long nowSec = 1_780_000_000L;
        const string epKey = "127.0.0.1:41234";
        const uint gen = 3u;

        byte[] tokenK1 = CosmeticEntitlementVerifier.MintSignedToken(
            accountId: "acct-alpha-01",
            keyId: "k1",
            issuedAtUnix: nowSec - 60,
            expiresAtUnix: nowSec + 3600,
            devicePublicKey: devicePub,
            grantedSkuIds: new ushort[] { 205, 102, 201, 102 }, // intentionally unsorted + duplicate -> normalized
            issuerPrivateKeySeed: issuer1Priv);

        Assert.True(CosmeticEntitlementTokenCodec.TryDecode(tokenK1, out CosmeticEntitlementToken? decoded));
        Assert.NotNull(decoded);
        Assert.Equal((byte)1, decoded!.Version);
        Assert.Equal("acct-alpha-01", decoded.AccountId);
        Assert.Equal("k1", decoded.KeyId);
        Assert.Equal(new ushort[] { 102, 201, 205 }, decoded.GrantedSkuIds);

        JoinChallengeMsg challenge = CosmeticEntitlementVerifier.IssueChallenge(hmacKey, epKey, gen, nowSec);
        byte[] validPop = CosmeticEntitlementVerifier.SignPopChallenge(challenge, tokenK1, devicePriv);

        // 1. Single trusted key { k1 }
        var keysOnlyK1 = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuer1Pub };
        CosmeticVerificationResult resSingle = CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysOnlyK1, challenge, tokenK1, validPop);
        Assert.True(resSingle.IsValid, resSingle.FailureReason);
        Assert.Equal("acct-alpha-01", resSingle.AccountId);
        Assert.Equal("k1", resSingle.KeyId);
        Assert.Contains((ushort)102, resSingle.VerifiedSkuIds);
        Assert.Contains((ushort)201, resSingle.VerifiedSkuIds);
        Assert.Contains((ushort)205, resSingle.VerifiedSkuIds);
        Assert.DoesNotContain((ushort)302, resSingle.VerifiedSkuIds);

        // 2. Multi-key rotation { k2, k1 } verifies both k1 and freshly minted k2 tokens
        var keysRotated = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["k2"] = issuer2Pub,
            ["k1"] = issuer1Pub
        };
        Assert.True(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, tokenK1, validPop).IsValid);

        byte[] tokenK2 = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-alpha-01", "k2", nowSec - 30, nowSec + 3600, devicePub, new ushort[] { 302 }, issuer2Priv);
        byte[] popK2 = CosmeticEntitlementVerifier.SignPopChallenge(challenge, tokenK2, devicePriv);
        CosmeticVerificationResult resK2 = CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, tokenK2, popK2);
        Assert.True(resK2.IsValid, resK2.FailureReason);
        Assert.Contains((ushort)302, resK2.VerifiedSkuIds);

        // 3. Corrupted AccountId byte -> rejected
        byte[] badAccountBlob = (byte[])tokenK1.Clone();
        int accountStart = 19 + 1 + 2; // domain tag + version + uint16 len
        badAccountBlob[accountStart] ^= 0x01;
        byte[] badAccountPop = CosmeticEntitlementVerifier.SignPopChallenge(challenge, badAccountBlob, devicePriv);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, badAccountBlob, badAccountPop).IsValid);

        // 4. Mutated GrantedSkuIds byte -> rejected
        byte[] badSkuBlob = (byte[])tokenK1.Clone();
        badSkuBlob[badSkuBlob.Length - CosmeticEntitlementTokenCodec.IssuerSignatureLength - 2] ^= 0x01;
        byte[] badSkuPop = CosmeticEntitlementVerifier.SignPopChallenge(challenge, badSkuBlob, devicePriv);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, badSkuBlob, badSkuPop).IsValid);

        // 5. Corrupted IssuerSignature -> rejected
        byte[] badSigBlob = (byte[])tokenK1.Clone();
        badSigBlob[^1] ^= 0x80;
        byte[] badSigPop = CosmeticEntitlementVerifier.SignPopChallenge(challenge, badSigBlob, devicePriv);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, badSigBlob, badSigPop).IsValid);

        // 6. Unknown KeyId -> rejected
        var keysOnlyK2 = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k2"] = issuer2Pub };
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysOnlyK2, challenge, tokenK1, validPop).IsValid);

        // 7. Wrong DevicePublicKey / PoP signed by wrong device seed -> rejected
        byte[] wrongDevicePop = CosmeticEntitlementVerifier.SignPopChallenge(challenge, tokenK1, wrongDevicePriv);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec, keysRotated, challenge, tokenK1, wrongDevicePop).IsValid);

        // 8. Expired token -> rejected
        JoinChallengeMsg expiredTimeChallenge = CosmeticEntitlementVerifier.IssueChallenge(hmacKey, epKey, gen, nowSec + 3601);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, nowSec + 3601, keysRotated,
            expiredTimeChallenge,
            tokenK1,
            CosmeticEntitlementVerifier.SignPopChallenge(expiredTimeChallenge, tokenK1, devicePriv)).IsValid);

        // 8b. Cross-endpoint & cross-MatchGeneration & expired challenge cookie -> rejected
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, "127.0.0.1:59999", gen, nowSec, keysRotated, challenge, tokenK1, validPop).IsValid);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen + 1, nowSec, keysRotated, challenge, tokenK1, validPop).IsValid);
        Assert.False(CosmeticEntitlementVerifier.VerifyTokenAndPop(
            hmacKey, epKey, gen, challenge.ChallengeExpiresUnix + 1, keysRotated, challenge, tokenK1, validPop).IsValid);

        // 9. Trailing garbage & unsorted/duplicate/zero SKU wire blobs rejected by strict codec
        byte[] trailingGarbage = new byte[tokenK1.Length + 1];
        Buffer.BlockCopy(tokenK1, 0, trailingGarbage, 0, tokenK1.Length);
        Assert.False(CosmeticEntitlementTokenCodec.TryDecode(trailingGarbage, out _));

        // Swap the last two SKUs (201, 205 -> 205, 201) -> unsorted rejected by TryDecode
        byte[] unsortedSkuBlob = (byte[])tokenK1.Clone();
        int lastSkuOffset = unsortedSkuBlob.Length - CosmeticEntitlementTokenCodec.IssuerSignatureLength - 2;
        int prevSkuOffset = lastSkuOffset - 2;
        (unsortedSkuBlob[prevSkuOffset], unsortedSkuBlob[lastSkuOffset]) = (unsortedSkuBlob[lastSkuOffset], unsortedSkuBlob[prevSkuOffset]);
        (unsortedSkuBlob[prevSkuOffset + 1], unsortedSkuBlob[lastSkuOffset + 1]) = (unsortedSkuBlob[lastSkuOffset + 1], unsortedSkuBlob[prevSkuOffset + 1]);
        Assert.False(CosmeticEntitlementTokenCodec.TryDecode(unsortedSkuBlob, out _));

        // Duplicate SKU (201, 201) -> rejected by TryDecode
        byte[] dupSkuBlob = (byte[])tokenK1.Clone();
        dupSkuBlob[lastSkuOffset] = dupSkuBlob[prevSkuOffset];
        dupSkuBlob[lastSkuOffset + 1] = dupSkuBlob[prevSkuOffset + 1];
        Assert.False(CosmeticEntitlementTokenCodec.TryDecode(dupSkuBlob, out _));

        // 10. Pinned live Bifrost issuer key & CLI/env key parser merges & validates key length
        Assert.True(CosmeticTrustedKeys.DefaultKeys.TryGetValue(
            CosmeticTrustedKeys.DefaultBifrostKeyId, out byte[]? pinnedDefaultKey));
        Assert.Equal(
            Convert.FromBase64String(CosmeticTrustedKeys.DefaultBifrostPublicKeyBase64),
            pinnedDefaultKey);

        string envSpec = $"k1={Convert.ToBase64String(issuer1Pub)}";
        string[] cliSpecs = { $"k2:{Convert.ToBase64String(issuer2Pub)}" };
        var emptyBase = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        Assert.True(CosmeticTrustedKeys.TryParseAndMerge(
            emptyBase, envSpec, cliSpecs, out var parsedEmptyBase, out string? parseErrEmpty), parseErrEmpty);
        Assert.Equal(2, parsedEmptyBase.Count);
        Assert.Equal(issuer1Pub, parsedEmptyBase["k1"]);
        Assert.Equal(issuer2Pub, parsedEmptyBase["k2"]);

        Assert.True(CosmeticTrustedKeys.TryParseAndMerge(
            CosmeticTrustedKeys.DefaultKeys, envSpec, cliSpecs, out var parsedKeys, out string? parseErr), parseErr);
        Assert.Equal(CosmeticTrustedKeys.DefaultKeys.Count + 2, parsedKeys.Count);
        Assert.Equal(pinnedDefaultKey, parsedKeys[CosmeticTrustedKeys.DefaultBifrostKeyId]);
        Assert.Equal(issuer1Pub, parsedKeys["k1"]);
        Assert.Equal(issuer2Pub, parsedKeys["k2"]);
        Assert.False(CosmeticTrustedKeys.TryParseAndMerge(
            CosmeticTrustedKeys.DefaultKeys, "badkey=AAAA", null, out _, out _));
    }

    [Fact]
    public void CosmeticEntitlementStore_PersistsSeparatelyFromGameSettings()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rtd-cut28b-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string authPath = Path.Combine(dir, CosmeticEntitlementStore.DefaultFileName);
            string settingsPath = Path.Combine(dir, GameSettings.DefaultFileName);

            var store = new CosmeticEntitlementStore(authPath);
            CosmeticAuthCredentials created = store.LoadCredentials(createIfMissing: true);
            Assert.Equal(32, created.DevicePrivateKeySeed.Length);
            Assert.Equal(32, created.DevicePublicKey.Length);
            Assert.False(created.HasToken);
            Assert.True(File.Exists(authPath));

            var (issuerPriv, _) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
            byte[] token = CosmeticEntitlementVerifier.MintSignedToken(
                "acct-store", "k1", 1_780_000_000, 1_780_003_600, created.DevicePublicKey, new ushort[] { 102 }, issuerPriv);
            store.SaveToken(token);

            var reloadedStore = new CosmeticEntitlementStore(authPath);
            CosmeticAuthCredentials reloaded = reloadedStore.LoadCredentials(createIfMissing: false);
            Assert.True(reloaded.HasToken);
            Assert.Equal(created.DevicePrivateKeySeed, reloaded.DevicePrivateKeySeed);
            Assert.Equal(created.DevicePublicKey, reloaded.DevicePublicKey);
            Assert.Equal(token, reloaded.RawTokenBytes);

            // Confirm GameSettingsData never serializes private key seed or signed token
            var gs = new GameSettings(settingsPath);
            gs.SetCosmetics(FullRequestedLoadout, persist: true);
            string settingsJson = File.ReadAllText(settingsPath);
            Assert.DoesNotContain("devicePrivateKeySeed", settingsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tokenBase64", settingsJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StrictServer_UdpPopEndToEnd_StripsUnentitledSlot_SyncsDescendingPodBeforeTouchdown_AndBlocksReplayAndExpiry()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var trustedKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuerPub };

        var (deviceAPriv, deviceAPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (attackerPriv, attackerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (expiredDevicePriv, expiredDevicePub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long nowSec = nowMs / 1000;

        // Peer A is granted [102, 201, 205] but intentionally MISSING pod.imperial_gold (302)!
        byte[] peerAToken = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-peer-a",
            "k1",
            nowSec - 60,
            nowSec + 3600,
            deviceAPub,
            new ushort[] { 102, 201, 205 },
            issuerPriv);

        var expectedStrippedA = new CosmeticLoadout
        {
            LiveryId = "livery.valere_brass",
            DorsalBoltOnId = "bolton.imperial_halo",
            ShoulderBoltOnId = "bolton.pauldron_vanes",
            PodAccentId = string.Empty // 302 MUST be silently stripped!
        };

        // Expired token for Peer D (valid signature & valid PoP, expired timestamp)
        byte[] expiredToken = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-expired-d",
            "k1",
            nowSec - 7200,
            nowSec - 60,
            expiredDevicePub,
            new ushort[] { 102, 201, 205, 302 },
            issuerPriv);

        // Strict dedicated server (default allowAllCosmetics == false) on open Desert arena with active initial wave drop pods
        using var host = new ServerMatchHost(
            IPAddress.Loopback,
            0,
            seed: 42,
            ArenaMapKind.Desert,
            maxHumans: 12,
            autoRestartSec: 0,
            trustedIssuerPublicKeys: trustedKeys);
        Assert.False(host.AllowAllCosmetics);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

        // First join Peer B (unauthenticated observer) so Peer B is already connected before Peer A joins
        using var peerB = new RemoteArenaSession(ep, host.LocalPeerId, "ObserverB");
        Assert.True(PumpUntil(host, new[] { peerB }, () => peerB.IsJoined, ref nowMs, 3000), "Observer Peer B must join");

        // Join Peer A with valid token + PoP; capture exact PoP handshake tuple to attempt UDP replay!
        JoinChallengeMsg? capturedChallenge = null;
        byte[]? capturedToken = null;
        byte[]? capturedPopSig = null;

        var credsA = new CosmeticAuthCredentials(deviceAPriv, deviceAPub, peerAToken);
        using var peerA = new RemoteArenaSession(ep, host.LocalPeerId, "PilotA", requestedCosmetics: FullRequestedLoadout, authCredentials: credsA)
        {
            DebugOnJoinChallengeAnswered = (ch, tok, sig) =>
            {
                capturedChallenge = ch;
                capturedToken = tok;
                capturedPopSig = sig;
            }
        };

        // Step until Peer A completes 2-RTT PoP handshake while wave-0 contender drop pods are still descending!
        Assert.True(PumpUntil(host, new[] { peerA, peerB }, () => peerA.IsJoined, ref nowMs, 3000), "Authenticated Peer A must join");
        Assert.NotNull(capturedChallenge);
        Assert.NotNull(capturedToken);
        Assert.NotNull(capturedPopSig);

        int slotA = peerA.LocalContenderId;
        Assert.Equal(expectedStrippedA, host.Session.State.Contenders[slotA].Cosmetics);
        Assert.Equal(expectedStrippedA, peerA.LocalContender.Cosmetics);

        // Ensure Peer A's slot is actively descending in an OrbitalPod before touchdown & Peer B sees it in PVS
        var podA = host.Session.State.OrbitalDrop.ActivePods.FirstOrDefault(
            p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == slotA);
        Assert.NotNull(podA);
        Assert.True(host.Session.State.Contenders[slotA].Lifecycle == ContenderLifecycle.Deploying,
            "Peer A should still be in Deploying drop pod before touchdown");

        // Pump a few ticks so Peer B receives Peer A's EntitySyncSnapshotMsg + descending pod before touchdown
        bool peerBObservedPodAndCosmetics = PumpUntil(
            host,
            new[] { peerA, peerB },
            () =>
                host.Session.State.Contenders[slotA].Lifecycle == ContenderLifecycle.Deploying &&
                peerB.ActivePods.Any(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == slotA) &&
                Equals(peerB.ViewState.Contenders[slotA].Cosmetics, expectedStrippedA),
            ref nowMs,
            2000);
        Assert.True(
            peerBObservedPodAndCosmetics,
            $"Peer B must observe Peer A's server-stripped cosmetics BEFORE touchdown (peerB cosmetics={peerB.ViewState.Contenders[slotA].Cosmetics}, podCount={peerB.ActivePods.Count}, lifecycleA={host.Session.State.Contenders[slotA].Lifecycle})");

        // Attacker C1: replays Peer A's exact token bytes, signed with Attacker's wrong DevicePrivateKeySeed
        var attackerWrongKeyCreds = new CosmeticAuthCredentials(attackerPriv, attackerPub, peerAToken);
        using var attackerC1 = new RemoteArenaSession(ep, host.LocalPeerId, "AttackerWrongKey", requestedCosmetics: FullRequestedLoadout, authCredentials: attackerWrongKeyCreds);
        Assert.True(PumpUntil(host, new[] { peerA, peerB, attackerC1 }, () => attackerC1.IsJoined, ref nowMs, 3000),
            "Fail-open play: Attacker with bad PoP must still be admitted to play");
        Assert.Equal(CosmeticLoadout.Default, host.Session.State.Contenders[attackerC1.LocalContenderId].Cosmetics);
        Assert.Equal(CosmeticLoadout.Default, attackerC1.LocalContender.Cosmetics);

        // Attacker C2: replays Peer A's EXACT sniffed (ChallengeEcho, TokenBytes, PopSignature) from another UDP endpoint
        var attackerReplayCreds = new CosmeticAuthCredentials(attackerPriv, attackerPub, peerAToken);
        using var attackerC2 = new RemoteArenaSession(ep, host.LocalPeerId, "AttackerReplay", requestedCosmetics: FullRequestedLoadout, authCredentials: attackerReplayCreds)
        {
            DebugOverrideChallengeResponse = _ => (capturedChallenge!, capturedToken!, capturedPopSig!)
        };
        Assert.True(PumpUntil(host, new[] { peerA, peerB, attackerC1, attackerC2 }, () => attackerC2.IsJoined, ref nowMs, 3000),
            "Fail-open play: Replayed UDP PoP must still be admitted to play");
        Assert.Equal(CosmeticLoadout.Default, host.Session.State.Contenders[attackerC2.LocalContenderId].Cosmetics);
        Assert.Equal(CosmeticLoadout.Default, attackerC2.LocalContender.Cosmetics);

        // Expired token Peer D -> admitted cleanly with all paid cosmetics stripped to stock
        var expiredCreds = new CosmeticAuthCredentials(expiredDevicePriv, expiredDevicePub, expiredToken);
        using var peerD = new RemoteArenaSession(ep, host.LocalPeerId, "ExpiredPilot", requestedCosmetics: FullRequestedLoadout, authCredentials: expiredCreds);
        Assert.True(PumpUntil(host, new[] { peerA, peerB, attackerC1, attackerC2, peerD }, () => peerD.IsJoined, ref nowMs, 3000),
            "Fail-open play: Expired token client must still be admitted to play");
        Assert.Equal(CosmeticLoadout.Default, host.Session.State.Contenders[peerD.LocalContenderId].Cosmetics);
        Assert.Equal(CosmeticLoadout.Default, peerD.LocalContender.Cosmetics);
    }

    [Fact]
    public void StatelessChallenge_AllocatesZeroPendingPeersBeforePopCompletion()
    {
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (devicePriv, devicePub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long nowSec = nowMs / 1000;

        byte[] token = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-stateless", "k1", nowSec - 60, nowSec + 3600, devicePub, new ushort[] { 102 }, issuerPriv);
        var trustedKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuerPub };

        using var host = new ServerMatchHost(
            IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert,
            maxHumans: 12, autoRestartSec: 0, trustedIssuerPublicKeys: trustedKeys);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

        bool sawChallenge = false;
        var creds = new CosmeticAuthCredentials(devicePriv, devicePub, token);
        using var client = new RemoteArenaSession(ep, host.LocalPeerId, "StatelessCheck", requestedCosmetics: FullRequestedLoadout, authCredentials: creds)
        {
            DebugOverrideChallengeResponse = ch =>
            {
                sawChallenge = true;
                // At the exact moment the server issued JoinChallengeMsg, zero ConnectedPeer entries were allocated!
                Assert.Equal(0, host.RemotePeerCount);
                byte[] sig = CosmeticEntitlementVerifier.SignPopChallenge(ch, creds.RawTokenBytes!, creds.DevicePrivateKeySeed);
                return (ch, creds.RawTokenBytes!, sig);
            }
        };

        Assert.True(PumpUntil(host, new[] { client }, () => client.IsJoined, ref nowMs, 3000));
        Assert.True(sawChallenge);
        Assert.Equal(1, host.RemotePeerCount);
    }

    [Fact]
    public void AllowAllCosmetics_AdmitsUnauthenticatedCatalogSkus_AndRetirePeerRevertsToStock()
    {
        using var host = new ServerMatchHost(
            IPAddress.Loopback,
            0,
            seed: 42,
            ArenaMapKind.Desert,
            maxHumans: 12,
            autoRestartSec: 0,
            startInLobby: true,
            allowAllCosmetics: true);
        Assert.True(host.AllowAllCosmetics);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var peerA = new RemoteArenaSession(ep, host.LocalPeerId, "PermissiveA", requestedCosmetics: FullRequestedLoadout);
        using var peerB = new RemoteArenaSession(ep, host.LocalPeerId, "ObserverB");
        Assert.True(PumpUntil(host, new[] { peerA, peerB }, () => peerA.IsJoined && peerB.IsJoined, ref nowMs, 3000));

        int slotA = peerA.LocalContenderId;
        Assert.Equal(FullRequestedLoadout, host.Session.State.Contenders[slotA].Cosmetics);
        Assert.Equal(FullRequestedLoadout, peerA.LocalContender.Cosmetics);

        // Lobby snapshot carries PackedCosmetics for human slot A
        var lobby = host.BuildLobbySnapshotDto();
        Assert.NotNull(lobby);
        var slotDto = lobby!.Slots.Single(s => s.SlotId == slotA);
        Assert.Equal(CosmeticCatalog.PackWire(FullRequestedLoadout), slotDto.PackedCosmetics);

        // Peer B receives Peer A's cosmetics via lobby/entity sync
        Assert.True(PumpUntil(host, new[] { peerA, peerB },
            () => Equals(peerB.ViewState.Contenders[slotA].Cosmetics, FullRequestedLoadout),
            ref nowMs, 2000));

        // Disconnect Peer A -> RetirePeer resets slot A back to CosmeticLoadout.Default & bumps LoadoutVersion
        int versionBeforeLeave = host.Session.State.Contenders[slotA].LoadoutVersion;
        peerA.Dispose();

        // Advance past IdleTimeoutMs or receive disconnect to retire Peer A
        nowMs += ServerMatchHost.IdleTimeoutMs + 500;
        Assert.True(PumpUntil(host, new[] { peerB },
            () =>
                !host.Session.State.Contenders[slotA].IsHuman &&
                Equals(host.Session.State.Contenders[slotA].Cosmetics, CosmeticLoadout.Default) &&
                host.Session.State.Contenders[slotA].LoadoutVersion > versionBeforeLeave &&
                Equals(peerB.ViewState.Contenders[slotA].Cosmetics, CosmeticLoadout.Default),
            ref nowMs, 3000),
            "RetirePeer must clear disconnected slot back to CosmeticLoadout.Default and replicate revert to Observer B");
    }

    [Fact]
    public void ResetMatch_PreservesListenHostAndConnectedPeerCosmetics_AndStrictRemotePeerCosmetics()
    {
        var hostInitialCosmetics = new CosmeticLoadout
        {
            LiveryId = "livery.obsidian_crimson",
            DorsalBoltOnId = "bolton.twin_stacks",
            ShoulderBoltOnId = "bolton.side_antennas",
            PodAccentId = "pod.hellfire_ember"
        };
        var hostUpdatedCosmetics = new CosmeticLoadout
        {
            LiveryId = "livery.auralian_ivory",
            DorsalBoltOnId = "bolton.imperial_halo",
            ShoulderBoltOnId = "bolton.flank_trophy_plates",
            PodAccentId = CosmeticCatalog.PodMatchLiveryId
        };

        // Part 1: ListenHostArenaSession (defaults allowAllCosmetics: true) + Remote Peer across ResetMatch
        using var listenHost = new ListenHostArenaSession(
            IPAddress.Loopback,
            0,
            seed: 42,
            ArenaMapKind.Desert,
            startInLobby: false,
            hostCosmetics: hostInitialCosmetics);
        Assert.True(listenHost.Host.AllowAllCosmetics);
        Assert.Equal(hostInitialCosmetics, listenHost.LocalContender.Cosmetics);

        // Update via authoritative SetHostCosmetics API
        listenHost.Host.SetHostCosmetics(hostUpdatedCosmetics);
        Assert.Equal(hostUpdatedCosmetics, listenHost.LocalContender.Cosmetics);
        Assert.Equal(hostUpdatedCosmetics, listenHost.Host.HostApprovedCosmetics);

        var listenEp = new IPEndPoint(IPAddress.Loopback, listenHost.Host.BoundPort);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var listenPeer = new RemoteArenaSession(listenEp, listenHost.Host.LocalPeerId, "FriendPeer", requestedCosmetics: FullRequestedLoadout);
        Assert.True(PumpUntil(listenHost.Host, new[] { listenPeer }, () => listenPeer.IsJoined, ref nowMs, 3000));

        int peerSlot = listenPeer.LocalContenderId;
        Assert.Equal(FullRequestedLoadout, listenHost.ViewState.Contenders[peerSlot].Cosmetics);
        Assert.Equal(FullRequestedLoadout, listenPeer.LocalContender.Cosmetics);

        uint genBefore = listenHost.Host.MatchGeneration;
        listenHost.Host.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
        Assert.Equal(genBefore + 1, listenHost.Host.MatchGeneration);

        // Immediately after ResetMatch, server ArenaSession has BOTH host and peer cosmetics preserved
        Assert.Equal(hostUpdatedCosmetics, listenHost.LocalContender.Cosmetics);
        Assert.Equal(FullRequestedLoadout, listenHost.ViewState.Contenders[peerSlot].Cosmetics);

        // Pump so Remote Peer receives MatchResetEvent.FullInitialState and verify client ViewState matches
        Assert.True(PumpUntil(listenHost.Host, new[] { listenPeer },
            () =>
                listenPeer.ViewState.Seed == 43 &&
                listenPeer.ViewState.MapKind == ArenaMapKind.Sion &&
                Equals(listenPeer.LocalContender.Cosmetics, FullRequestedLoadout),
            ref nowMs, 3000),
            "Remote peer must retain its approved cosmetics after MatchResetEvent");

        // Place host and peer adjacent in Sion so PVS exposes host to peer, verify peer sees hostUpdatedCosmetics too
        var peerState = listenHost.Host.Session.State.Contenders[peerSlot];
        listenHost.Host.Session.SetContenderPose(0, peerState.X + 18f, peerState.Z, 0f);
        Assert.True(PumpUntil(listenHost.Host, new[] { listenPeer },
            () => Equals(listenPeer.ViewState.Contenders[0].Cosmetics, hostUpdatedCosmetics),
            ref nowMs, 3000),
            "Remote peer must observe ListenHost's preserved cosmetics after ResetMatch");

        // Part 2: Strict dedicated ServerMatchHost + Ed25519/PoP authenticated peer across ResetMatch
        var (issuerPriv, issuerPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        var (devPriv, devPub) = CosmeticEntitlementVerifier.GenerateEd25519KeyPair();
        long nowSec = nowMs / 1000;
        byte[] strictToken = CosmeticEntitlementVerifier.MintSignedToken(
            "acct-strict-reset", "k1", nowSec - 30, nowSec + 3600, devPub, new ushort[] { 102, 201 }, issuerPriv);
        var expectedStrict = new CosmeticLoadout { LiveryId = "livery.valere_brass", DorsalBoltOnId = "bolton.imperial_halo" };

        using var strictHost = new ServerMatchHost(
            IPAddress.Loopback,
            0,
            seed: 100,
            ArenaMapKind.Desert,
            autoRestartSec: 0,
            trustedIssuerPublicKeys: new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuerPub });
        var strictEp = new IPEndPoint(IPAddress.Loopback, strictHost.BoundPort);

        using var strictPeer = new RemoteArenaSession(
            strictEp,
            strictHost.LocalPeerId,
            "StrictPilot",
            requestedCosmetics: FullRequestedLoadout,
            authCredentials: new CosmeticAuthCredentials(devPriv, devPub, strictToken));
        Assert.True(PumpUntil(strictHost, new[] { strictPeer }, () => strictPeer.IsJoined, ref nowMs, 3000));

        int strictSlot = strictPeer.LocalContenderId;
        Assert.Equal(expectedStrict, strictHost.Session.State.Contenders[strictSlot].Cosmetics);

        strictHost.ResetMatch(101, ArenaMapKind.Sion, startInLobby: false);
        Assert.Equal(expectedStrict, strictHost.Session.State.Contenders[strictSlot].Cosmetics);
        Assert.True(PumpUntil(strictHost, new[] { strictPeer },
            () => strictPeer.ViewState.Seed == 101 && Equals(strictPeer.LocalContender.Cosmetics, expectedStrict),
            ref nowMs, 3000),
            "Strict authenticated peer must preserve verified cosmetics across ResetMatch");
    }

    [Fact]
    public void WireGuards_ProtocolVersion6_CorePvsZeroByteDelta_ClientInput38Bytes()
    {
        Assert.Equal((ushort)10, ServerMatchHost.ProtocolVersion);
        Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);

        // ClientInputPacket remains strictly 38 B
        byte[] inputBytes = SnapshotCodec.EncodeClientInput(new ClientInputPacket(
            MatchGeneration: 1,
            InputSeq: 7,
            ClientSendMs: 1234,
            Input: new PlayerInput(1f, -0.5f, 10f, 20f, true, false, false, 2f, 0.5f)));
        Assert.Equal(38, inputBytes.Length);

        // CorePvs has strictly 0 B delta between stock cosmetics and full 4-slot cosmetics
        var stateStock = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
        var stateFull = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true);
        stateFull.Contenders[0].Cosmetics = FullRequestedLoadout;

        var contenders = new List<NetContenderState>
        {
            new()
            {
                SlotId = 1,
                Alive = true,
                IsHuman = true,
                Pos = new Vector3(12f, 2f, -8f),
                Rot = Quaternion.Identity,
                Vel = new Vector3(3f, 0f, 1f),
                AimYaw = 0.25f,
                AimPitchDeg = 5f,
                Throttle = 0.5f,
                Steer = 0.1f,
                CoreHpRatio = 1f,
                MaxThermalRatio = 0.2f
            }
        };

        byte[] pvsStock = SnapshotCodec.EncodeCorePvs(
            1, 10, 20, 1.0f, 5, 100, 400f, MatchPhase.Active, null, 0, 0x0003,
            stateStock.Contenders[0], Vector3.Zero, contenders, Array.Empty<NetWalkerEntry>(), Array.Empty<NetSpectatorState>());
        byte[] pvsFull = SnapshotCodec.EncodeCorePvs(
            1, 10, 20, 1.0f, 5, 100, 400f, MatchPhase.Active, null, 0, 0x0003,
            stateFull.Contenders[0], Vector3.Zero, contenders, Array.Empty<NetWalkerEntry>(), Array.Empty<NetSpectatorState>());

        Assert.Equal(pvsStock.Length, pvsFull.Length);
        Assert.Equal(pvsStock, pvsFull);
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
