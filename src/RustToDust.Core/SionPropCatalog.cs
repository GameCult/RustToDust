using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RustToDust.Core
{
    public enum SionPropKind : byte
    {
        VineTrellisRow4m = 0,
        LaPosteMailbox = 1,
        PostAutoShelter = 2,
        StreetLantern = 3,
        ValaisFlag13Star = 4,
        SionFlag2Star = 5,
    }

    public readonly record struct SionPropPlacement(
        SionPropKind Kind,
        byte Tx,
        byte Tz,
        byte VariantFlags,
        float X,
        float Y,
        float Z,
        float YawRad,
        float Scale);

    public sealed class SionPropCatalog
    {
        public const int HeaderBytes = 24;
        public const int RecordBytes = 24;

        public static readonly SionPropCatalog Empty = new(Array.Empty<SionPropPlacement>(), 6, string.Empty);

        private readonly SionPropPlacement[] _props;

        private SionPropCatalog(SionPropPlacement[] props, int typeCount, string assetHash)
        {
            _props = props;
            TypeCount = typeCount;
            AssetHash = assetHash;
        }

        public IReadOnlyList<SionPropPlacement> Props => _props;
        public ReadOnlySpan<SionPropPlacement> AsSpan() => _props;
        public int Count => _props.Length;
        public int TypeCount { get; }
        public string AssetHash { get; }

        public static SionPropCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionPropCatalog ParseBytes(byte[] raw, string sourceName = "props_sion.rdpr")
        {
            if (raw.Length < HeaderBytes)
            {
                throw new InvalidDataException($"RDPR file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'D' || hdr[2] != (byte)'P' || hdr[3] != (byte)'R')
            {
                throw new InvalidDataException($"Invalid RDPR magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RDPR version {version} in '{sourceName}'.");
            }

            int typeCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)));
            int instCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4)));
            int compBytes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4)));

            if (raw.Length != HeaderBytes + compBytes)
            {
                throw new InvalidDataException($"RDPR compressed length mismatch in '{sourceName}': {raw.Length} != {HeaderBytes + compBytes}.");
            }

            byte[] uncomp = new byte[instCount * RecordBytes];
            using (var ms = new MemoryStream(raw, HeaderBytes, compBytes, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int total = 0;
                while (total < uncomp.Length)
                {
                    int read = zlib.Read(uncomp, total, uncomp.Length - total);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RDPR '{sourceName}' at {total}/{uncomp.Length}.");
                    }
                    total += read;
                }
            }

            var props = new SionPropPlacement[instCount];
            ReadOnlySpan<byte> span = uncomp;
            int off = 0;
            for (int i = 0; i < instCount; i++)
            {
                var kind = (SionPropKind)span[off];
                byte tx = span[off + 1];
                byte tz = span[off + 2];
                byte vflags = span[off + 3];
                float x = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 4, 4));
                float y = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 8, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 12, 4));
                float yaw = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 16, 4));
                float scale = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 20, 4));
                off += RecordBytes;
                props[i] = new SionPropPlacement(kind, tx, tz, vflags, x, y, z, yaw, scale);
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionPropCatalog(props, typeCount, assetHash);
        }
    }
}
