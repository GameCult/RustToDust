using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;

namespace RustToDust.Core
{
    /// <summary>
    /// Pure-C# binary reader for Sion Valere &amp; Tourbillon hero cliff meshes (.rclf v1).
    /// Zero Godot dependencies.
    /// </summary>
    public sealed class SionHeroCliffMesh
    {
        public const int FormatVersion = 1;
        public const int HeaderBytes = 64;
        public const int VertexStrideBytes = 36;
        public const int IndexStrideBytes = 4;

        private SionHeroCliffMesh(
            int version,
            int vertexCount,
            int indexCount,
            Vector3 boundsMin,
            Vector3 boundsMax,
            float uvWorldScaleM,
            float maxDispM,
            byte[] vertexBytes,
            byte[] indexBytes)
        {
            Version = version;
            VertexCount = vertexCount;
            IndexCount = indexCount;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
            UvWorldScaleM = uvWorldScaleM;
            MaxDispM = maxDispM;
            VertexBytes = vertexBytes;
            IndexBytes = indexBytes;
        }

        public int Version { get; }
        public int VertexCount { get; }
        public int IndexCount { get; }
        public int TriangleCount => IndexCount / 3;
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public float UvWorldScaleM { get; }
        public float MaxDispM { get; }
        public byte[] VertexBytes { get; }
        public byte[] IndexBytes { get; }

        public Vector3 GetPosition(int vertexIndex)
        {
            int o = vertexIndex * VertexStrideBytes;
            ReadOnlySpan<byte> s = VertexBytes.AsSpan(o, 12);
            return new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(8, 4)));
        }

        public Vector3 GetNormal(int vertexIndex)
        {
            int o = vertexIndex * VertexStrideBytes + 12;
            ReadOnlySpan<byte> s = VertexBytes.AsSpan(o, 12);
            return new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(8, 4)));
        }

        public Vector2 GetUv(int vertexIndex)
        {
            int o = vertexIndex * VertexStrideBytes + 24;
            ReadOnlySpan<byte> s = VertexBytes.AsSpan(o, 8);
            return new Vector2(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4, 4)));
        }

        public uint GetMaskRgba(int vertexIndex)
        {
            int o = vertexIndex * VertexStrideBytes + 32;
            return BinaryPrimitives.ReadUInt32LittleEndian(VertexBytes.AsSpan(o, 4));
        }

        public uint GetIndex(int indexOffset)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(IndexBytes.AsSpan(indexOffset * IndexStrideBytes, 4));
        }

        public static bool TryLoad(string path, out SionHeroCliffMesh? mesh)
        {
            mesh = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            try
            {
                byte[] raw = File.ReadAllBytes(path);
                return TryParse(raw, out mesh);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        public static bool TryParse(byte[] raw, out SionHeroCliffMesh? mesh)
        {
            mesh = null;
            if (raw is null || raw.Length < HeaderBytes)
            {
                return false;
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'C' || hdr[2] != (byte)'L' || hdr[3] != (byte)'F')
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != FormatVersion)
            {
                return false;
            }

            uint vertexCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            uint indexCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            if (vertexCountU == 0 || indexCountU == 0 || (indexCountU % 3) != 0)
            {
                return false;
            }

            var boundsMin = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(16, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(20, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(24, 4)));
            var boundsMax = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(28, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(32, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(36, 4)));
            float uvWorldScaleM = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(40, 4));
            float maxDispM = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(44, 4));
            uint rawPayloadBytesU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(48, 4));
            uint compressedBytesU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(52, 4));

            long vertByteCountL = (long)vertexCountU * VertexStrideBytes;
            long idxByteCountL = (long)indexCountU * IndexStrideBytes;
            long expectedRawL = vertByteCountL + idxByteCountL;
            if (expectedRawL != rawPayloadBytesU || expectedRawL > int.MaxValue)
            {
                return false;
            }

            if (compressedBytesU == 0 || HeaderBytes + (long)compressedBytesU > raw.Length)
            {
                return false;
            }

            int vertexCount = (int)vertexCountU;
            int indexCount = (int)indexCountU;
            int vertByteCount = (int)vertByteCountL;
            int idxByteCount = (int)idxByteCountL;
            int rawPayloadBytes = (int)rawPayloadBytesU;
            int compressedBytes = (int)compressedBytesU;

            byte[] payload = new byte[rawPayloadBytes];
            try
            {
                using var ms = new MemoryStream(raw, HeaderBytes, compressedBytes, writable: false);
                using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                int totalRead = 0;
                while (totalRead < rawPayloadBytes)
                {
                    int n = zs.Read(payload, totalRead, rawPayloadBytes - totalRead);
                    if (n <= 0)
                    {
                        return false;
                    }
                    totalRead += n;
                }
                if (zs.ReadByte() != -1)
                {
                    return false;
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }

            byte[] vertexBytes = new byte[vertByteCount];
            byte[] indexBytes = new byte[idxByteCount];
            Buffer.BlockCopy(payload, 0, vertexBytes, 0, vertByteCount);
            Buffer.BlockCopy(payload, vertByteCount, indexBytes, 0, idxByteCount);

            mesh = new SionHeroCliffMesh(
                (int)version,
                vertexCount,
                indexCount,
                boundsMin,
                boundsMax,
                uvWorldScaleM,
                maxDispM,
                vertexBytes,
                indexBytes);
            return true;
        }
    }
}
