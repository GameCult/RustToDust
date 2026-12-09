using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace RustToDust.Core
{
    /// <summary>
    /// Immutable offline-verifiable cosmetic entitlement token signed by an issuer Ed25519 key
    /// and bound to a client device's Ed25519 Proof-of-Possession (<c>cnf</c>) public key.
    /// Pure .NET 8 contract shared identically between game servers, clients, and Bifrost minting.
    /// </summary>
    public sealed record CosmeticEntitlementToken(
        byte Version,
        string AccountId,
        string KeyId,
        long IssuedAtUnix,
        long ExpiresAtUnix,
        byte[] DevicePublicKey,
        ushort[] GrantedSkuIds,
        byte[] IssuerSignature);

    /// <summary>
    /// Canonical domain-separated binary encoder and strict decoder for <see cref="CosmeticEntitlementToken"/>.
    /// Wire layout: <c>[SigningPayload || 64 B raw Ed25519 IssuerSignature]</c>.
    /// </summary>
    public static class CosmeticEntitlementTokenCodec
    {
        public const byte CurrentVersion = 1;
        public const int DevicePublicKeyLength = 32;
        public const int IssuerSignatureLength = 64;
        public const int MinAccountIdUtf8Bytes = 1;
        public const int MaxAccountIdUtf8Bytes = 64;
        public const int MinKeyIdUtf8Bytes = 1;
        public const int MaxKeyIdUtf8Bytes = 32;
        public const int MaxGrantedSkuCount = 512;

        // 19-byte ASCII domain tag: "rtd.entitlement.v1\0"
        private static ReadOnlySpan<byte> DomainTag => "rtd.entitlement.v1\0"u8;

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// Filters out invalid <c>0</c> short IDs, deduplicates, and sorts ascending for canonical token encoding.
        /// </summary>
        public static ushort[] NormalizeSkuIds(IEnumerable<ushort>? skuIds)
        {
            if (skuIds is null)
            {
                return Array.Empty<ushort>();
            }

            var set = new HashSet<ushort>();
            foreach (ushort id in skuIds)
            {
                if (id != 0)
                {
                    set.Add(id);
                }
            }

            if (set.Count == 0)
            {
                return Array.Empty<ushort>();
            }

            var sorted = new ushort[set.Count];
            set.CopyTo(sorted);
            Array.Sort(sorted);
            return sorted;
        }

        /// <summary>
        /// Computes the exact byte length of the canonical signed preimage for the given fields.
        /// Throws <see cref="ArgumentException"/> if any field violates the canonical contract.
        /// </summary>
        public static int GetSigningPayloadLength(
            byte version,
            string accountId,
            string keyId,
            ReadOnlySpan<byte> devicePublicKey,
            ReadOnlySpan<ushort> grantedSkuIds)
        {
            ValidateFields(version, accountId, keyId, devicePublicKey, grantedSkuIds, out int accountBytes, out int keyBytes);
            return DomainTag.Length
                + 1 // Version
                + 2 + accountBytes
                + 2 + keyBytes
                + 8 // IssuedAtUnix
                + 8 // ExpiresAtUnix
                + DevicePublicKeyLength
                + 2 + (grantedSkuIds.Length * 2);
        }

        /// <summary>
        /// Writes the canonical signed preimage into <paramref name="destination"/> and returns the byte count written.
        /// </summary>
        public static int WriteSigningPayload(
            Span<byte> destination,
            byte version,
            string accountId,
            string keyId,
            long issuedAtUnix,
            long expiresAtUnix,
            ReadOnlySpan<byte> devicePublicKey,
            ReadOnlySpan<ushort> grantedSkuIds)
        {
            ValidateFields(version, accountId, keyId, devicePublicKey, grantedSkuIds, out int accountByteLen, out int keyByteLen);
            int totalLen = DomainTag.Length + 1 + 2 + accountByteLen + 2 + keyByteLen + 8 + 8 + DevicePublicKeyLength + 2 + (grantedSkuIds.Length * 2);
            if (destination.Length < totalLen)
            {
                throw new ArgumentException($"Destination span too small ({destination.Length} < {totalLen}).", nameof(destination));
            }

            int offset = 0;
            DomainTag.CopyTo(destination.Slice(offset, DomainTag.Length));
            offset += DomainTag.Length;

            destination[offset++] = version;

            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)accountByteLen);
            offset += 2;
            StrictUtf8.GetBytes(accountId, destination.Slice(offset, accountByteLen));
            offset += accountByteLen;

            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)keyByteLen);
            offset += 2;
            StrictUtf8.GetBytes(keyId, destination.Slice(offset, keyByteLen));
            offset += keyByteLen;

            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), issuedAtUnix);
            offset += 8;

            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(offset, 8), expiresAtUnix);
            offset += 8;

            devicePublicKey.CopyTo(destination.Slice(offset, DevicePublicKeyLength));
            offset += DevicePublicKeyLength;

            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)grantedSkuIds.Length);
            offset += 2;

            for (int i = 0; i < grantedSkuIds.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), grantedSkuIds[i]);
                offset += 2;
            }

            return offset;
        }

        /// <summary>
        /// Builds a newly allocated canonical signing preimage byte array.
        /// </summary>
        public static byte[] BuildSigningPayload(
            byte version,
            string accountId,
            string keyId,
            long issuedAtUnix,
            long expiresAtUnix,
            ReadOnlySpan<byte> devicePublicKey,
            ReadOnlySpan<ushort> grantedSkuIds)
        {
            int len = GetSigningPayloadLength(version, accountId, keyId, devicePublicKey, grantedSkuIds);
            byte[] payload = new byte[len];
            WriteSigningPayload(payload, version, accountId, keyId, issuedAtUnix, expiresAtUnix, devicePublicKey, grantedSkuIds);
            return payload;
        }

        /// <summary>
        /// Encodes a signed <see cref="CosmeticEntitlementToken"/> into its canonical wire blob
        /// (<c>[SigningPayload || 64 B IssuerSignature]</c>).
        /// </summary>
        public static byte[] Encode(CosmeticEntitlementToken token)
        {
            ArgumentNullException.ThrowIfNull(token);
            if (token.DevicePublicKey is null)
            {
                throw new ArgumentException("DevicePublicKey is required.", nameof(token));
            }
            if (token.GrantedSkuIds is null)
            {
                throw new ArgumentException("GrantedSkuIds is required.", nameof(token));
            }
            if (token.IssuerSignature is null || token.IssuerSignature.Length != IssuerSignatureLength)
            {
                throw new ArgumentException($"IssuerSignature must be exactly {IssuerSignatureLength} bytes.", nameof(token));
            }

            int payloadLen = GetSigningPayloadLength(
                token.Version,
                token.AccountId,
                token.KeyId,
                token.DevicePublicKey,
                token.GrantedSkuIds);

            byte[] blob = new byte[payloadLen + IssuerSignatureLength];
            WriteSigningPayload(
                blob.AsSpan(0, payloadLen),
                token.Version,
                token.AccountId,
                token.KeyId,
                token.IssuedAtUnix,
                token.ExpiresAtUnix,
                token.DevicePublicKey,
                token.GrantedSkuIds);
            token.IssuerSignature.AsSpan().CopyTo(blob.AsSpan(payloadLen, IssuerSignatureLength));
            return blob;
        }

        public static bool TryDecode(ReadOnlySpan<byte> wireBlob, out CosmeticEntitlementToken? token) =>
            TryDecode(wireBlob, out token, out _);

        /// <summary>
        /// Strictly decodes a canonical wire blob, rejecting unknown domain tags, bad version,
        /// invalid lengths/UTF-8, unsorted or duplicate SKU IDs, zero SKU IDs, or trailing garbage.
        /// Outputs <paramref name="signingPayload"/> sliced directly from <paramref name="wireBlob"/>.
        /// </summary>
        public static bool TryDecode(
            ReadOnlySpan<byte> wireBlob,
            out CosmeticEntitlementToken? token,
            out ReadOnlySpan<byte> signingPayload)
        {
            token = null;
            signingPayload = default;

            int minHeader = DomainTag.Length + 1 + 2 + MinAccountIdUtf8Bytes + 2 + MinKeyIdUtf8Bytes + 8 + 8 + DevicePublicKeyLength + 2 + IssuerSignatureLength;
            if (wireBlob.Length < minHeader)
            {
                return false;
            }

            if (!wireBlob.Slice(0, DomainTag.Length).SequenceEqual(DomainTag))
            {
                return false;
            }

            int offset = DomainTag.Length;
            byte version = wireBlob[offset++];
            if (version != CurrentVersion)
            {
                return false;
            }

            if (offset + 2 > wireBlob.Length) return false;
            int accountLen = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
            offset += 2;
            if (accountLen < MinAccountIdUtf8Bytes || accountLen > MaxAccountIdUtf8Bytes || offset + accountLen > wireBlob.Length)
            {
                return false;
            }

            string accountId;
            try
            {
                accountId = StrictUtf8.GetString(wireBlob.Slice(offset, accountLen));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(accountId))
            {
                return false;
            }
            offset += accountLen;

            if (offset + 2 > wireBlob.Length) return false;
            int keyLen = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
            offset += 2;
            if (keyLen < MinKeyIdUtf8Bytes || keyLen > MaxKeyIdUtf8Bytes || offset + keyLen > wireBlob.Length)
            {
                return false;
            }

            string keyId;
            try
            {
                keyId = StrictUtf8.GetString(wireBlob.Slice(offset, keyLen));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(keyId))
            {
                return false;
            }
            offset += keyLen;

            if (offset + 8 + 8 + DevicePublicKeyLength + 2 > wireBlob.Length)
            {
                return false;
            }

            long issuedAtUnix = BinaryPrimitives.ReadInt64LittleEndian(wireBlob.Slice(offset, 8));
            offset += 8;

            long expiresAtUnix = BinaryPrimitives.ReadInt64LittleEndian(wireBlob.Slice(offset, 8));
            offset += 8;

            byte[] devicePubKey = wireBlob.Slice(offset, DevicePublicKeyLength).ToArray();
            offset += DevicePublicKeyLength;

            int skuCount = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
            offset += 2;
            if (skuCount > MaxGrantedSkuCount)
            {
                return false;
            }

            int skuBytes = skuCount * 2;
            if (offset + skuBytes + IssuerSignatureLength != wireBlob.Length)
            {
                // Rejects both truncated blobs and trailing garbage
                return false;
            }

            ushort[] grantedSkuIds = skuCount == 0 ? Array.Empty<ushort>() : new ushort[skuCount];
            ushort prevSku = 0;
            for (int i = 0; i < skuCount; i++)
            {
                ushort sku = BinaryPrimitives.ReadUInt16LittleEndian(wireBlob.Slice(offset, 2));
                offset += 2;
                if (sku == 0 || (i > 0 && sku <= prevSku))
                {
                    return false;
                }
                grantedSkuIds[i] = sku;
                prevSku = sku;
            }

            int payloadLength = offset;
            byte[] issuerSig = wireBlob.Slice(offset, IssuerSignatureLength).ToArray();

            signingPayload = wireBlob.Slice(0, payloadLength);
            token = new CosmeticEntitlementToken(
                version,
                accountId,
                keyId,
                issuedAtUnix,
                expiresAtUnix,
                devicePubKey,
                grantedSkuIds,
                issuerSig);
            return true;
        }

        private static void ValidateFields(
            byte version,
            string accountId,
            string keyId,
            ReadOnlySpan<byte> devicePublicKey,
            ReadOnlySpan<ushort> grantedSkuIds,
            out int accountByteLen,
            out int keyByteLen)
        {
            if (version != CurrentVersion)
            {
                throw new ArgumentException($"Unsupported entitlement token version {version} (expected {CurrentVersion}).", nameof(version));
            }
            if (string.IsNullOrWhiteSpace(accountId))
            {
                throw new ArgumentException("AccountId must be non-empty.", nameof(accountId));
            }
            accountByteLen = StrictUtf8.GetByteCount(accountId);
            if (accountByteLen < MinAccountIdUtf8Bytes || accountByteLen > MaxAccountIdUtf8Bytes)
            {
                throw new ArgumentException($"AccountId UTF-8 length must be {MinAccountIdUtf8Bytes}..{MaxAccountIdUtf8Bytes} bytes.", nameof(accountId));
            }
            if (string.IsNullOrWhiteSpace(keyId))
            {
                throw new ArgumentException("KeyId must be non-empty.", nameof(keyId));
            }
            keyByteLen = StrictUtf8.GetByteCount(keyId);
            if (keyByteLen < MinKeyIdUtf8Bytes || keyByteLen > MaxKeyIdUtf8Bytes)
            {
                throw new ArgumentException($"KeyId UTF-8 length must be {MinKeyIdUtf8Bytes}..{MaxKeyIdUtf8Bytes} bytes.", nameof(keyId));
            }
            if (devicePublicKey.Length != DevicePublicKeyLength)
            {
                throw new ArgumentException($"DevicePublicKey must be exactly {DevicePublicKeyLength} bytes.", nameof(devicePublicKey));
            }
            if (grantedSkuIds.Length > MaxGrantedSkuCount)
            {
                throw new ArgumentException($"GrantedSkuIds count exceeds maximum ({MaxGrantedSkuCount}).", nameof(grantedSkuIds));
            }

            ushort prev = 0;
            for (int i = 0; i < grantedSkuIds.Length; i++)
            {
                ushort sku = grantedSkuIds[i];
                if (sku == 0)
                {
                    throw new ArgumentException("GrantedSkuIds cannot contain 0.", nameof(grantedSkuIds));
                }
                if (i > 0 && sku <= prev)
                {
                    throw new ArgumentException("GrantedSkuIds must be strictly sorted and deduplicated.", nameof(grantedSkuIds));
                }
                prev = sku;
            }
        }
    }
}
