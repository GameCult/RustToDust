using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace RustToDust.Core
{
    public sealed class SionTrackCatalog
    {
        public const int HeaderBytes = 24;
        public const int RecordBytes = 44;

        public static readonly SionTrackCatalog Empty = new(Array.Empty<TerrainBrush>(), 1.85f, 0.22f, string.Empty);

        private readonly TerrainBrush[] _brushes;

        private SionTrackCatalog(
            TerrainBrush[] brushes,
            float trackBedHalfWidthDefault,
            float bermHeightScale,
            string assetHash)
        {
            _brushes = brushes;
            TrackBedHalfWidthDefault = trackBedHalfWidthDefault;
            BermHeightScale = bermHeightScale;
            AssetHash = assetHash;
        }

        public IReadOnlyList<TerrainBrush> Brushes => _brushes;
        public int Count => _brushes.Length;
        public float TrackBedHalfWidthDefault { get; }
        public float BermHeightScale { get; }
        public string AssetHash { get; }

        public static SionTrackCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionTrackCatalog ParseBytes(byte[] raw, string sourceName = "tracks_sion.rdtk")
        {
            if (raw.Length < HeaderBytes)
            {
                throw new InvalidDataException($"RDTK file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'D' || hdr[2] != (byte)'T' || hdr[3] != (byte)'K')
            {
                throw new InvalidDataException($"Invalid RDTK magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RDTK version {version} in '{sourceName}'.");
            }

            int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)));
            float bedDefault = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(12, 4));
            float bermScale = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(16, 4));

            int expectedLen = HeaderBytes + count * RecordBytes;
            if (raw.Length != expectedLen)
            {
                throw new InvalidDataException($"RDTK length mismatch in '{sourceName}': {raw.Length} != {expectedLen}.");
            }

            var brushes = new TerrainBrush[count];
            ReadOnlySpan<byte> span = raw.AsSpan(HeaderBytes);
            int off = 0;
            for (int i = 0; i < count; i++)
            {
                float x = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 4, 4));
                float rot = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 8, 4));
                float halfLen = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 12, 4));
                float halfWidth = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 16, 4));
                float elevOffset = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 20, 4));
                float r = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 24, 4));
                float g = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 28, 4));
                float b = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 32, 4));
                float rough = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 36, 4));
                float gradeWeight = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 40, 4));
                off += RecordBytes;

                // Note: Metallic packs demGradeWeight [0..1] and Roughness packs berm/roughness weight
                // so the 48-byte GPU TerrainRenderer.GpuBrush layout stays unchanged!
                brushes[i] = new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.GradedTrack,
                    X: x,
                    Z: z,
                    RotationRad: rot,
                    RadiusX: halfLen,
                    RadiusZ: halfWidth,
                    HeightDelta: elevOffset,
                    Roughness: rough,
                    Metallic: gradeWeight,
                    AlbedoR: r,
                    AlbedoG: g,
                    AlbedoB: b,
                    Dynamic: false);
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionTrackCatalog(brushes, bedDefault, bermScale, assetHash);
        }
    }
}
