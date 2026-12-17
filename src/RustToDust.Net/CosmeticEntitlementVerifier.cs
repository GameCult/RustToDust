using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RustToDust.Core;

namespace RustToDust.Net
{
    /// <summary>
    /// Trusted cosmetic entitlement issuer Ed25519 public keys keyed by <c>KeyId</c> (supports multi-key rotation).
    /// </summary>
    public static class CosmeticTrustedKeys
    {
        public const string DefaultBifrostKeyId = "bifrost_rtd_2026_12";
        public const string DefaultBifrostPublicKeyBase64 = "L4uu1cZhrlBeZ5fk2bJvZab+fIqJFAkgyPgUKxvOS+g=";
        public const string DefaultBifrostKeySpec = DefaultBifrostKeyId + ":" + DefaultBifrostPublicKeyBase64;

        public static readonly IReadOnlyDictionary<string, byte[]> DefaultKeys = BuildDefaultKeys();

        private static IReadOnlyDictionary<string, byte[]> BuildDefaultKeys()
        {
            if (!IsValidKeyId(DefaultBifrostKeyId))
            {
                throw new InvalidOperationException($"Invalid pinned Bifrost KeyId '{DefaultBifrostKeyId}'.");
            }

            byte[] decoded = Convert.FromBase64String(DefaultBifrostPublicKeyBase64);
            if (decoded.Length != CosmeticEntitlementVerifier.PublicKeyLength)
            {
                throw new InvalidOperationException(
                    $"Pinned Bifrost issuer key '{DefaultBifrostKeyId}' must decode to {CosmeticEntitlementVerifier.PublicKeyLength} bytes (got {decoded.Length}).");
            }

            var dict = new Dictionary<string, byte[]>(1, StringComparer.Ordinal)
            {
                [DefaultBifrostKeyId] = decoded
            };
            return new ReadOnlyDictionary<string, byte[]>(dict);
        }

        /// <summary>
        /// Validates an issuer KeyId: 1..32 printable ASCII characters (0x21..0x7E),
        /// forbidding whitespace and <c>CosmeticTrustedKeys</c> delimiters (<c>:</c>, <c>=</c>, <c>,</c>, <c>;</c>).
        /// </summary>
        public static bool IsValidKeyId(string? keyId)
        {
            if (string.IsNullOrEmpty(keyId) ||
                keyId.Length < CosmeticEntitlementTokenCodec.MinKeyIdUtf8Bytes ||
                keyId.Length > CosmeticEntitlementTokenCodec.MaxKeyIdUtf8Bytes)
            {
                return false;
            }

            for (int i = 0; i < keyId.Length; i++)
            {
                char c = keyId[i];
                if (c < 0x21 || c > 0x7E || c is ':' or '=' or ',' or ';')
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Merges <paramref name="baseKeys"/>, <paramref name="fetchedKeys"/>, and authoritative <paramref name="explicitKeys"/>
        /// in increasing precedence, cloning 32-byte key buffers and skipping any invalid key entries.
        /// </summary>
        public static IReadOnlyDictionary<string, byte[]> TryMergeKeys(
            IReadOnlyDictionary<string, byte[]>? baseKeys,
            IReadOnlyDictionary<string, byte[]>? fetchedKeys,
            IReadOnlyDictionary<string, byte[]>? explicitKeys)
        {
            var dict = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            AddValidKeys(dict, baseKeys);
            AddValidKeys(dict, fetchedKeys);
            AddValidKeys(dict, explicitKeys);
            return new ReadOnlyDictionary<string, byte[]>(dict);
        }

        private static void AddValidKeys(Dictionary<string, byte[]> target, IReadOnlyDictionary<string, byte[]>? source)
        {
            if (source is null)
            {
                return;
            }

            foreach (var kv in source)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                string kid = kv.Key.Trim();
                if (!IsValidKeyId(kid) || kv.Value is not { Length: CosmeticEntitlementVerifier.PublicKeyLength })
                {
                    continue;
                }

                byte[] copy = new byte[CosmeticEntitlementVerifier.PublicKeyLength];
                Buffer.BlockCopy(kv.Value, 0, copy, 0, CosmeticEntitlementVerifier.PublicKeyLength);
                target[kid] = copy;
            }
        }

        /// <summary>
        /// Parses issuer key overrides from an environment string (<c>kid=b64,kid2=b64</c> or <c>kid:b64,...</c>)
        /// and/or repeated CLI arguments (<c>kid:b64</c> or <c>kid=b64</c>), merging them on top of <paramref name="baseKeys"/>.
        /// </summary>
        public static bool TryParseAndMerge(
            IReadOnlyDictionary<string, byte[]>? baseKeys,
            string? envSpec,
            IEnumerable<string>? cliSpecs,
            out IReadOnlyDictionary<string, byte[]> merged,
            out string? error)
        {
            error = null;
            var dict = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            AddValidKeys(dict, baseKeys);

            if (!string.IsNullOrWhiteSpace(envSpec))
            {
                string[] parts = envSpec.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (!TryParseEntry(parts[i], out string kid, out byte[] pubKey, out error))
                    {
                        merged = dict;
                        return false;
                    }
                    dict[kid] = pubKey;
                }
            }

            if (cliSpecs is not null)
            {
                foreach (string entry in cliSpecs)
                {
                    if (!TryParseEntry(entry, out string kid, out byte[] pubKey, out error))
                    {
                        merged = dict;
                        return false;
                    }
                    dict[kid] = pubKey;
                }
            }

            merged = dict;
            return true;
        }

        private static bool TryParseEntry(string raw, out string kid, out byte[] pubKey, out string? error)
        {
            kid = string.Empty;
            pubKey = Array.Empty<byte>();
            error = null;

            string trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                error = "Empty issuer key entry.";
                return false;
            }

            int sepIdx = trimmed.IndexOf(':');
            int eqIdx = trimmed.IndexOf('=');
            int splitIdx = sepIdx >= 0 && (eqIdx < 0 || sepIdx < eqIdx) ? sepIdx : eqIdx;
            if (splitIdx <= 0 || splitIdx >= trimmed.Length - 1)
            {
                error = $"Expected '<kid>:<base64>' or '<kid>=<base64>', got '{trimmed}'.";
                return false;
            }

            kid = trimmed.Substring(0, splitIdx).Trim();
            string b64 = trimmed.Substring(splitIdx + 1).Trim();
            if (!IsValidKeyId(kid))
            {
                error = $"Issuer KeyId '{kid}' must be 1..{CosmeticEntitlementTokenCodec.MaxKeyIdUtf8Bytes} printable ASCII chars without ':', '=', ',', or ';'.";
                return false;
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(b64);
            }
            catch (FormatException)
            {
                error = $"Issuer key '{kid}' has invalid Base64.";
                return false;
            }

            if (decoded.Length != CosmeticEntitlementVerifier.PublicKeyLength)
            {
                error = $"Issuer key '{kid}' must decode to exactly {CosmeticEntitlementVerifier.PublicKeyLength} raw Ed25519 public key bytes (got {decoded.Length}).";
                return false;
            }

            pubKey = decoded;
            return true;
        }
    }

    public readonly record struct CosmeticVerificationResult(
        bool IsValid,
        string FailureReason,
        string? AccountId,
        string? KeyId,
        IReadOnlySet<ushort> VerifiedSkuIds)
    {
        public static CosmeticVerificationResult Fail(string reason) =>
            new(false, reason, null, null, CosmeticEntitlementVerifier.EmptySkuSet);
    }

    /// <summary>
    /// Offline RFC 8032 Ed25519 entitlement verifier and stateless HMAC-SHA256 UDP Proof-of-Possession challenge engine.
    /// Zero runtime HTTP or database calls; fail-closed on cosmetics while keeping play fail-open.
    /// </summary>
    public static class CosmeticEntitlementVerifier
    {
        public const int ChallengeNonceLength = 16;
        public const int ChallengeHmacKeyLength = 32;
        public const int ChallengeMacLength = 32;
        public const int ChallengeTtlSeconds = 20;
        public const int MaxClockSkewFutureSeconds = 300;
        public const int PrivateKeySeedLength = 32;
        public const int PublicKeyLength = CosmeticEntitlementTokenCodec.DevicePublicKeyLength;
        public const int SignatureLength = CosmeticEntitlementTokenCodec.IssuerSignatureLength;

        public static readonly IReadOnlySet<ushort> EmptySkuSet = new HashSet<ushort>();

        // 15-byte ASCII domain tag: "rtd.joinpop.v1\0"
        private static ReadOnlySpan<byte> PopDomainTag => "rtd.joinpop.v1\0"u8;

        // 16-byte ASCII domain tag: "rtd.joinchal.v1\0"
        private static ReadOnlySpan<byte> ChallengeMacDomainTag => "rtd.joinchal.v1\0"u8;

        public static readonly int PopSigningPayloadLength =
            PopDomainTag.Length + ChallengeNonceLength + sizeof(uint) + sizeof(uint) + SHA256.HashSizeInBytes;

        /// <summary>
        /// Generates a fresh RFC 8032 Ed25519 raw 32-byte private seed and 32-byte public key.
        /// </summary>
        public static (byte[] PrivateKeySeed, byte[] PublicKey) GenerateEd25519KeyPair()
        {
            byte[] privateSeed = RandomNumberGenerator.GetBytes(PrivateKeySeedLength);
            byte[] publicKey = new byte[PublicKeyLength];
            Ed25519.GeneratePublicKey(privateSeed, 0, publicKey, 0);
            return (privateSeed, publicKey);
        }

        /// <summary>
        /// Derives the 32-byte raw Ed25519 public key from a 32-byte private key seed.
        /// </summary>
        public static byte[] DeriveEd25519PublicKey(ReadOnlySpan<byte> privateKeySeed)
        {
            if (privateKeySeed.Length != PrivateKeySeedLength)
            {
                throw new ArgumentException($"Private key seed must be exactly {PrivateKeySeedLength} bytes.", nameof(privateKeySeed));
            }
            byte[] seedArr = privateKeySeed.ToArray();
            byte[] pub = new byte[PublicKeyLength];
            Ed25519.GeneratePublicKey(seedArr, 0, pub, 0);
            return pub;
        }

        /// <summary>
        /// Mints a canonical wire-encoded <see cref="CosmeticEntitlementToken"/> signed with raw Ed25519.
        /// </summary>
        public static byte[] MintSignedToken(
            string accountId,
            string keyId,
            long issuedAtUnix,
            long expiresAtUnix,
            ReadOnlySpan<byte> devicePublicKey,
            IEnumerable<ushort>? grantedSkuIds,
            ReadOnlySpan<byte> issuerPrivateKeySeed)
        {
            if (issuerPrivateKeySeed.Length != PrivateKeySeedLength)
            {
                throw new ArgumentException($"Issuer private key seed must be exactly {PrivateKeySeedLength} bytes.", nameof(issuerPrivateKeySeed));
            }

            ushort[] normalizedSkus = CosmeticEntitlementTokenCodec.NormalizeSkuIds(grantedSkuIds);
            byte[] signingPayload = CosmeticEntitlementTokenCodec.BuildSigningPayload(
                CosmeticEntitlementTokenCodec.CurrentVersion,
                accountId,
                keyId,
                issuedAtUnix,
                expiresAtUnix,
                devicePublicKey,
                normalizedSkus);

            byte[] privArr = issuerPrivateKeySeed.ToArray();
            byte[] signature = new byte[SignatureLength];
            Ed25519.Sign(privArr, 0, signingPayload, 0, signingPayload.Length, signature, 0);

            byte[] blob = new byte[signingPayload.Length + SignatureLength];
            Buffer.BlockCopy(signingPayload, 0, blob, 0, signingPayload.Length);
            Buffer.BlockCopy(signature, 0, blob, signingPayload.Length, SignatureLength);
            return blob;
        }

        /// <summary>
        /// Issues a stateless HMAC-SHA256 authenticated challenge cookie for a joining UDP endpoint
        /// with zero server pending-peer heap retention.
        /// </summary>
        public static JoinChallengeMsg IssueChallenge(
            ReadOnlySpan<byte> challengeHmacKey,
            string endpointKey,
            uint matchGeneration,
            long nowUtcSec)
        {
            if (challengeHmacKey.Length != ChallengeHmacKeyLength)
            {
                throw new ArgumentException($"Challenge HMAC key must be {ChallengeHmacKeyLength} bytes.", nameof(challengeHmacKey));
            }

            byte[] serverNonce = RandomNumberGenerator.GetBytes(ChallengeNonceLength);
            Span<byte> saltBytes = stackalloc byte[4];
            RandomNumberGenerator.Fill(saltBytes);
            uint peerSessionSalt = BinaryPrimitives.ReadUInt32LittleEndian(saltBytes);
            long expiresUnix = nowUtcSec + ChallengeTtlSeconds;

            byte[] mac = ComputeChallengeMac(
                challengeHmacKey,
                endpointKey,
                serverNonce,
                peerSessionSalt,
                matchGeneration,
                expiresUnix);

            return new JoinChallengeMsg
            {
                ServerNonce = serverNonce,
                PeerSessionSalt = peerSessionSalt,
                MatchGeneration = matchGeneration,
                ChallengeExpiresUnix = expiresUnix,
                ChallengeMac = mac
            };
        }

        /// <summary>
        /// Computes the domain-separated HMAC-SHA256 cookie MAC binding endpoint, nonce, salt, match generation, and expiry.
        /// </summary>
        public static byte[] ComputeChallengeMac(
            ReadOnlySpan<byte> challengeHmacKey,
            string endpointKey,
            ReadOnlySpan<byte> serverNonce,
            uint peerSessionSalt,
            uint matchGeneration,
            long challengeExpiresUnix)
        {
            if (challengeHmacKey.Length != ChallengeHmacKeyLength)
            {
                throw new ArgumentException($"Challenge HMAC key must be {ChallengeHmacKeyLength} bytes.", nameof(challengeHmacKey));
            }
            if (serverNonce.Length != ChallengeNonceLength)
            {
                throw new ArgumentException($"ServerNonce must be {ChallengeNonceLength} bytes.", nameof(serverNonce));
            }

            string ep = endpointKey ?? string.Empty;
            int epByteCount = Encoding.UTF8.GetByteCount(ep);
            int totalLen = ChallengeMacDomainTag.Length + 2 + epByteCount + ChallengeNonceLength + 4 + 4 + 8;
            byte[] input = new byte[totalLen];

            int offset = 0;
            ChallengeMacDomainTag.CopyTo(input.AsSpan(offset, ChallengeMacDomainTag.Length));
            offset += ChallengeMacDomainTag.Length;

            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(offset, 2), (ushort)Math.Min(epByteCount, ushort.MaxValue));
            offset += 2;

            Encoding.UTF8.GetBytes(ep, 0, ep.Length, input, offset);
            offset += epByteCount;

            serverNonce.CopyTo(input.AsSpan(offset, ChallengeNonceLength));
            offset += ChallengeNonceLength;

            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(offset, 4), peerSessionSalt);
            offset += 4;

            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(offset, 4), matchGeneration);
            offset += 4;

            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(offset, 8), challengeExpiresUnix);

            return HMACSHA256.HashData(challengeHmacKey, input);
        }

        /// <summary>
        /// Builds the canonical domain-separated Proof-of-Possession signing payload:
        /// <c>"rtd.joinpop.v1\0" || ServerNonce(16) || PeerSessionSalt(u32 LE) || MatchGeneration(u32 LE) || SHA256(RawTokenBytes)(32)</c>.
        /// </summary>
        public static byte[] BuildPopSigningPayload(
            ReadOnlySpan<byte> serverNonce,
            uint peerSessionSalt,
            uint matchGeneration,
            ReadOnlySpan<byte> rawTokenBytes)
        {
            if (serverNonce.Length != ChallengeNonceLength)
            {
                throw new ArgumentException($"ServerNonce must be {ChallengeNonceLength} bytes.", nameof(serverNonce));
            }

            byte[] payload = new byte[PopSigningPayloadLength];
            int offset = 0;

            PopDomainTag.CopyTo(payload.AsSpan(offset, PopDomainTag.Length));
            offset += PopDomainTag.Length;

            serverNonce.CopyTo(payload.AsSpan(offset, ChallengeNonceLength));
            offset += ChallengeNonceLength;

            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset, 4), peerSessionSalt);
            offset += 4;

            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(offset, 4), matchGeneration);
            offset += 4;

            SHA256.HashData(rawTokenBytes, payload.AsSpan(offset, SHA256.HashSizeInBytes));
            return payload;
        }

        /// <summary>
        /// Signs a server <see cref="JoinChallengeMsg"/> bound to <paramref name="rawTokenBytes"/> using the device's Ed25519 seed.
        /// </summary>
        public static byte[] SignPopChallenge(
            JoinChallengeMsg challenge,
            ReadOnlySpan<byte> rawTokenBytes,
            ReadOnlySpan<byte> devicePrivateKeySeed)
        {
            ArgumentNullException.ThrowIfNull(challenge);
            if (devicePrivateKeySeed.Length != PrivateKeySeedLength)
            {
                throw new ArgumentException($"DevicePrivateKeySeed must be {PrivateKeySeedLength} bytes.", nameof(devicePrivateKeySeed));
            }
            if (challenge.ServerNonce is null || challenge.ServerNonce.Length != ChallengeNonceLength)
            {
                throw new ArgumentException($"Challenge ServerNonce must be {ChallengeNonceLength} bytes.", nameof(challenge));
            }

            byte[] popPayload = BuildPopSigningPayload(
                challenge.ServerNonce,
                challenge.PeerSessionSalt,
                challenge.MatchGeneration,
                rawTokenBytes);

            byte[] seedArr = devicePrivateKeySeed.ToArray();
            byte[] sig = new byte[SignatureLength];
            Ed25519.Sign(seedArr, 0, popPayload, 0, popPayload.Length, sig, 0);
            return sig;
        }

        /// <summary>
        /// Verifies the stateless UDP challenge cookie, token binary layout, issuer Ed25519 signature (supporting
        /// multi-key <c>KeyId</c> rotation), clock bounds, and device Ed25519 Proof-of-Possession signature.
        /// </summary>
        public static CosmeticVerificationResult VerifyTokenAndPop(
            ReadOnlySpan<byte> challengeHmacKey,
            string endpointKey,
            uint expectedMatchGeneration,
            long nowUtcSec,
            IReadOnlyDictionary<string, byte[]>? trustedIssuerPublicKeys,
            JoinChallengeMsg? challengeEcho,
            byte[]? rawTokenBytes,
            byte[]? popSignature)
        {
            if (challengeEcho is null)
            {
                return CosmeticVerificationResult.Fail("Missing challenge echo.");
            }
            if (challengeEcho.ServerNonce is null || challengeEcho.ServerNonce.Length != ChallengeNonceLength)
            {
                return CosmeticVerificationResult.Fail("Malformed challenge nonce.");
            }
            if (challengeEcho.ChallengeMac is null || challengeEcho.ChallengeMac.Length != ChallengeMacLength)
            {
                return CosmeticVerificationResult.Fail("Malformed challenge MAC.");
            }
            if (challengeEcho.MatchGeneration != expectedMatchGeneration)
            {
                return CosmeticVerificationResult.Fail("Challenge match generation mismatch.");
            }
            if (nowUtcSec > challengeEcho.ChallengeExpiresUnix)
            {
                return CosmeticVerificationResult.Fail("Challenge expired.");
            }

            byte[] expectedMac = ComputeChallengeMac(
                challengeHmacKey,
                endpointKey,
                challengeEcho.ServerNonce,
                challengeEcho.PeerSessionSalt,
                challengeEcho.MatchGeneration,
                challengeEcho.ChallengeExpiresUnix);
            if (!CryptographicOperations.FixedTimeEquals(challengeEcho.ChallengeMac, expectedMac))
            {
                return CosmeticVerificationResult.Fail("Challenge MAC mismatch.");
            }

            if (rawTokenBytes is null || rawTokenBytes.Length == 0)
            {
                return CosmeticVerificationResult.Fail("Missing entitlement token.");
            }
            if (!CosmeticEntitlementTokenCodec.TryDecode(rawTokenBytes, out CosmeticEntitlementToken? token, out ReadOnlySpan<byte> signingPayload) ||
                token is null)
            {
                return CosmeticVerificationResult.Fail("Malformed entitlement token.");
            }

            if (trustedIssuerPublicKeys is null ||
                !trustedIssuerPublicKeys.TryGetValue(token.KeyId, out byte[]? issuerPublicKey) ||
                issuerPublicKey is null ||
                issuerPublicKey.Length != PublicKeyLength)
            {
                return CosmeticVerificationResult.Fail($"Untrusted issuer KeyId '{token.KeyId}'.");
            }

            if (!Ed25519.Verify(token.IssuerSignature, 0, issuerPublicKey, 0, rawTokenBytes, 0, signingPayload.Length))
            {
                return CosmeticVerificationResult.Fail("Invalid issuer Ed25519 signature.");
            }

            if (token.IssuedAtUnix > token.ExpiresAtUnix)
            {
                return CosmeticVerificationResult.Fail("Invalid token validity window.");
            }
            if (token.IssuedAtUnix > nowUtcSec + MaxClockSkewFutureSeconds)
            {
                return CosmeticVerificationResult.Fail("Token issued in the future.");
            }
            if (nowUtcSec > token.ExpiresAtUnix)
            {
                return CosmeticVerificationResult.Fail("Entitlement token expired.");
            }

            if (popSignature is null || popSignature.Length != SignatureLength)
            {
                return CosmeticVerificationResult.Fail("Malformed PoP signature.");
            }

            byte[] popPayload = BuildPopSigningPayload(
                challengeEcho.ServerNonce,
                challengeEcho.PeerSessionSalt,
                challengeEcho.MatchGeneration,
                rawTokenBytes);
            if (!Ed25519.Verify(popSignature, 0, token.DevicePublicKey, 0, popPayload, 0, popPayload.Length))
            {
                return CosmeticVerificationResult.Fail("Invalid device PoP Ed25519 signature.");
            }

            var verifiedSkus = new HashSet<ushort>(token.GrantedSkuIds);
            return new CosmeticVerificationResult(
                IsValid: true,
                FailureReason: string.Empty,
                AccountId: token.AccountId,
                KeyId: token.KeyId,
                VerifiedSkuIds: verifiedSkus);
        }

        /// <summary>
        /// Filters a requested cosmetic loadout against a server-verified SKU short-ID set,
        /// silently stripping any unentitled or invalid slot to stock (<c>""</c>).
        /// </summary>
        public static CosmeticLoadout StripToVerified(CosmeticLoadout? requested, IReadOnlySet<ushort>? verifiedSkuIds)
        {
            if (requested is null || requested.IsEmpty || verifiedSkuIds is null || verifiedSkuIds.Count == 0)
            {
                return CosmeticLoadout.Default;
            }

            string livery = KeepVerifiedSlot(requested.LiveryId, CosmeticSlot.Livery, verifiedSkuIds);
            string dorsal = KeepVerifiedSlot(requested.DorsalBoltOnId, CosmeticSlot.DorsalBoltOn, verifiedSkuIds);
            string shoulder = KeepVerifiedSlot(requested.ShoulderBoltOnId, CosmeticSlot.ShoulderBoltOn, verifiedSkuIds);
            string pod = KeepVerifiedSlot(requested.PodAccentId, CosmeticSlot.PodAccent, verifiedSkuIds);

            if (string.IsNullOrEmpty(livery) &&
                string.IsNullOrEmpty(dorsal) &&
                string.IsNullOrEmpty(shoulder) &&
                string.IsNullOrEmpty(pod))
            {
                return CosmeticLoadout.Default;
            }

            return new CosmeticLoadout
            {
                LiveryId = livery,
                DorsalBoltOnId = dorsal,
                ShoulderBoltOnId = shoulder,
                PodAccentId = pod
            };
        }

        private static string KeepVerifiedSlot(string? rawId, CosmeticSlot slot, IReadOnlySet<ushort> verifiedSkuIds)
        {
            if (CosmeticCatalog.TryGetForSlot(rawId, slot, out CosmeticDef def) &&
                verifiedSkuIds.Contains(def.ShortId))
            {
                return def.Id;
            }
            return string.Empty;
        }
    }
}
