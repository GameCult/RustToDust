using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;

namespace RustToDust.Core
{
    public sealed class DecodedKitBrickmap
    {
        public DecodedKitBrickmap(
            uint version,
            Vector3 boundsMin,
            Vector3 boundsMax,
            float voxelSize,
            int coarseX,
            int coarseY,
            int coarseZ,
            int poolBricksX,
            int poolBricksY,
            int poolBricksZ,
            int occupiedBrickCount,
            int mipCount,
            byte[] coarseGridRgba,
            byte[] mip0Rgba,
            byte[] mip1Rgba,
            byte[] mip2Rgba,
            byte[] coarseVoxRgba,
            byte[][] coarsePrefiltNrmMips,
            byte[][] coarsePrefiltWeightsMips,
            byte[][] coarsePrefiltFixedMips)
        {
            Version = version;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
            VoxelSize = voxelSize;
            CoarseX = coarseX;
            CoarseY = coarseY;
            CoarseZ = coarseZ;
            PoolBricksX = poolBricksX;
            PoolBricksY = poolBricksY;
            PoolBricksZ = poolBricksZ;
            OccupiedBrickCount = occupiedBrickCount;
            MipCount = mipCount;
            CoarseGridRgba = coarseGridRgba;
            Mip0Rgba = mip0Rgba;
            Mip1Rgba = mip1Rgba;
            Mip2Rgba = mip2Rgba;
            CoarseVoxRgba = coarseVoxRgba;
            CoarsePrefiltNrmMips = coarsePrefiltNrmMips;
            CoarsePrefiltWeightsMips = coarsePrefiltWeightsMips;
            CoarsePrefiltFixedMips = coarsePrefiltFixedMips;
        }

        public uint Version { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public float VoxelSize { get; }
        public int CoarseX { get; }
        public int CoarseY { get; }
        public int CoarseZ { get; }
        public int PoolBricksX { get; }
        public int PoolBricksY { get; }
        public int PoolBricksZ { get; }
        public int OccupiedBrickCount { get; }
        public int MipCount { get; }
        public int CoarseMipCount => CoarsePrefiltNrmMips.Length;
        public byte[] CoarseGridRgba { get; }
        public byte[] Mip0Rgba { get; }
        public byte[] Mip1Rgba { get; }
        public byte[] Mip2Rgba { get; }
        public byte[] CoarseVoxRgba { get; }
        public byte[][] CoarsePrefiltNrmMips { get; }
        public byte[][] CoarsePrefiltWeightsMips { get; }
        public byte[][] CoarsePrefiltFixedMips { get; }

        public int PoolTexWidth => PoolBricksX * 8;
        public int PoolTexHeight => PoolBricksY * 8;
        public int PoolTexDepth => PoolBricksZ * 8;
    }

    /// <summary>
    /// Pure-C# decoder for <c>.rbrk</c> v2 sparse 2-level 8^3 + horizon prefiltered brickmap assets baked from Brokkr kit GLBs.
    /// Zero Godot dependencies: validates the 64-byte header, bounds, power-of-2 pool dimensions,
    /// ZLib payload, coarse cell pointers, voxel palette IDs (<c>0..31</c> or <c>255</c> empty),
    /// 16 cm <c>coarse_vox_tex</c>, and full-mip-chain prefiltered coarse textures down to <c>1x1x1</c>.
    /// </summary>
    public static class SionKitBrickmapDecoder
    {
        public const uint Magic = 0x4B524252u; // "RBRK" little-endian
        public const uint Version2 = 2u;
        public const int HeaderSize = 64;
        public const uint FlagZlib = 1u;

        public static (int W, int H, int D)[] ComputeCoarseMipDims(int coarseX, int coarseY, int coarseZ)
        {
            var list = new System.Collections.Generic.List<(int, int, int)>(8);
            int w = coarseX;
            int h = coarseY;
            int d = coarseZ;
            list.Add((w, h, d));
            while (w > 1 || h > 1 || d > 1)
            {
                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
                d = Math.Max(1, d >> 1);
                list.Add((w, h, d));
            }
            return list.ToArray();
        }

        public static DecodedKitBrickmap? DecodeFile(string rbrkPath)
        {
            if (string.IsNullOrWhiteSpace(rbrkPath) || !File.Exists(rbrkPath))
            {
                return null;
            }
            byte[] bytes = File.ReadAllBytes(rbrkPath);
            return DecodeBytes(bytes, rbrkPath);
        }

        public static DecodedKitBrickmap DecodeBytes(ReadOnlySpan<byte> bytes, string sourceName = "<memory>")
        {
            if (bytes.Length < HeaderSize)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' too small ({bytes.Length} bytes < {HeaderSize}).");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4));
            if (magic != Magic)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' invalid magic 0x{magic:X8}.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
            if (version != Version2)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' unsupported version {version} (expected {Version2}).");
            }

            var boundsMin = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(8, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(12, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(16, 4)));
            var boundsMax = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(20, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(24, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(28, 4)));
            float voxelSize = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(32, 4));

            if (!IsFinite(boundsMin) || !IsFinite(boundsMax) || !float.IsFinite(voxelSize) || voxelSize <= 0f)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' has non-finite or invalid bounds/voxel_size.");
            }
            if (boundsMax.X <= boundsMin.X || boundsMax.Y <= boundsMin.Y || boundsMax.Z <= boundsMin.Z)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' invalid bounds min={boundsMin} max={boundsMax}.");
            }

            ushort coarseX = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(36, 2));
            ushort coarseY = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(38, 2));
            ushort coarseZ = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(40, 2));
            if (coarseX == 0 || coarseY == 0 || coarseZ == 0 || coarseX > 512 || coarseY > 512 || coarseZ > 512)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' invalid coarse_dims {coarseX}x{coarseY}x{coarseZ}.");
            }

            ushort poolX = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(42, 2));
            ushort poolY = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(44, 2));
            ushort poolZ = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(46, 2));
            if (!IsPowerOfTwo(poolX) || !IsPowerOfTwo(poolY) || !IsPowerOfTwo(poolZ) ||
                poolX > 256 || poolY > 256 || poolZ > 256)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' invalid non-POT or oversized pool_bricks {poolX}x{poolY}x{poolZ}.");
            }

            uint occupiedCountU = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(48, 4));
            uint mipCountU = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(52, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(56, 4));

            long poolCapacity = (long)poolX * poolY * poolZ;
            if (occupiedCountU == 0 || occupiedCountU > poolCapacity)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' invalid occupied_brick_count {occupiedCountU} (pool capacity {poolCapacity}).");
            }
            if (mipCountU != 3u)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' expected mip_count=3, got {mipCountU}.");
            }
            if ((flags & ~FlagZlib) != 0u)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' unsupported flags 0x{flags:X}.");
            }

            long coarseBytesL = (long)coarseX * coarseY * coarseZ * 4L;
            long mip0BytesL = (long)poolX * 8L * poolY * 8L * poolZ * 8L * 4L;
            long mip1BytesL = (long)poolX * 4L * poolY * 4L * poolZ * 4L * 4L;
            long mip2BytesL = (long)poolX * 2L * poolY * 2L * poolZ * 2L * 4L;
            var coarseMipDims = ComputeCoarseMipDims(coarseX, coarseY, coarseZ);
            long prefiltChainBytesL = 0L;
            for (int m = 0; m < coarseMipDims.Length; m++)
            {
                var (mw, mh, md) = coarseMipDims[m];
                prefiltChainBytesL += (long)mw * mh * md * 4L;
            }
            long expectedTotalL = coarseBytesL + mip0BytesL + mip1BytesL + mip2BytesL + coarseBytesL + (prefiltChainBytesL * 3L);
            if (expectedTotalL > 512L * 1024L * 1024L)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' payload size {expectedTotalL} exceeds sanity cap.");
            }

            int coarseBytes = (int)coarseBytesL;
            int mip0Bytes = (int)mip0BytesL;
            int mip1Bytes = (int)mip1BytesL;
            int mip2Bytes = (int)mip2BytesL;
            int expectedTotal = (int)expectedTotalL;

            byte[] payload;
            ReadOnlySpan<byte> compressed = bytes.Slice(HeaderSize);
            if ((flags & FlagZlib) != 0u)
            {
                payload = new byte[expectedTotal];
                using var ms = new MemoryStream(compressed.ToArray(), writable: false);
                using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                int readTotal = 0;
                while (readTotal < expectedTotal)
                {
                    int n = zs.Read(payload, readTotal, expectedTotal - readTotal);
                    if (n <= 0)
                    {
                        throw new InvalidDataException($"Brickmap '{sourceName}' truncated ZLib payload ({readTotal}/{expectedTotal} bytes).");
                    }
                    readTotal += n;
                }
                Span<byte> extra = stackalloc byte[1];
                if (zs.Read(extra) != 0)
                {
                    throw new InvalidDataException($"Brickmap '{sourceName}' ZLib payload exceeds expected {expectedTotal} bytes.");
                }
            }
            else
            {
                if (compressed.Length != expectedTotal)
                {
                    throw new InvalidDataException($"Brickmap '{sourceName}' raw payload length {compressed.Length} != expected {expectedTotal}.");
                }
                payload = compressed.ToArray();
            }

            var coarseGrid = new byte[coarseBytes];
            var mip0 = new byte[mip0Bytes];
            var mip1 = new byte[mip1Bytes];
            var mip2 = new byte[mip2Bytes];
            var coarseVox = new byte[coarseBytes];

            int off = 0;
            Buffer.BlockCopy(payload, off, coarseGrid, 0, coarseBytes);
            off += coarseBytes;
            Buffer.BlockCopy(payload, off, mip0, 0, mip0Bytes);
            off += mip0Bytes;
            Buffer.BlockCopy(payload, off, mip1, 0, mip1Bytes);
            off += mip1Bytes;
            Buffer.BlockCopy(payload, off, mip2, 0, mip2Bytes);
            off += mip2Bytes;
            Buffer.BlockCopy(payload, off, coarseVox, 0, coarseBytes);
            off += coarseBytes;

            static byte[][] SliceMipChain(byte[] src, ref int cursor, (int W, int H, int D)[] dims)
            {
                var mips = new byte[dims.Length][];
                for (int m = 0; m < dims.Length; m++)
                {
                    int len = dims[m].W * dims[m].H * dims[m].D * 4;
                    var arr = new byte[len];
                    Buffer.BlockCopy(src, cursor, arr, 0, len);
                    cursor += len;
                    mips[m] = arr;
                }
                return mips;
            }

            byte[][] prefiltNrmMips = SliceMipChain(payload, ref off, coarseMipDims);
            byte[][] prefiltWeightsMips = SliceMipChain(payload, ref off, coarseMipDims);
            byte[][] prefiltFixedMips = SliceMipChain(payload, ref off, coarseMipDims);

            // Validate coarse pointers and palette IDs
            int coarseOccSeen = 0;
            for (int i = 0; i < coarseBytes; i += 4)
            {
                byte a = coarseGrid[i + 3];
                if (a == 0)
                {
                    continue;
                }
                if (a != 255)
                {
                    throw new InvalidDataException($"Brickmap '{sourceName}' invalid coarse alpha {a} at offset {i}.");
                }
                if (coarseGrid[i] >= poolX || coarseGrid[i + 1] >= poolY || coarseGrid[i + 2] >= poolZ)
                {
                    throw new InvalidDataException(
                        $"Brickmap '{sourceName}' coarse brick pointer ({coarseGrid[i]},{coarseGrid[i + 1]},{coarseGrid[i + 2]}) out of pool {poolX}x{poolY}x{poolZ}.");
                }
                coarseOccSeen++;
            }
            if (coarseOccSeen != (int)occupiedCountU)
            {
                throw new InvalidDataException($"Brickmap '{sourceName}' coarse occupied count {coarseOccSeen} != header {occupiedCountU}.");
            }

            ValidateVoxelPaletteIds(mip0, sourceName, "mip0");
            ValidateVoxelPaletteIds(mip1, sourceName, "mip1");
            ValidateVoxelPaletteIds(mip2, sourceName, "mip2");
            ValidateVoxelPaletteIds(coarseVox, sourceName, "coarse_vox");

            return new DecodedKitBrickmap(
                version,
                boundsMin,
                boundsMax,
                voxelSize,
                coarseX,
                coarseY,
                coarseZ,
                poolX,
                poolY,
                poolZ,
                (int)occupiedCountU,
                (int)mipCountU,
                coarseGrid,
                mip0,
                mip1,
                mip2,
                coarseVox,
                prefiltNrmMips,
                prefiltWeightsMips,
                prefiltFixedMips);
        }

        private static void ValidateVoxelPaletteIds(byte[] mipData, string sourceName, string mipLabel)
        {
            for (int i = 3; i < mipData.Length; i += 4)
            {
                byte matId = mipData[i];
                if (matId != 255 && matId > 31)
                {
                    throw new InvalidDataException(
                        $"Brickmap '{sourceName}' {mipLabel} invalid palette ID {matId} at byte {i}.");
                }
            }
        }

        private static bool IsFinite(Vector3 v) =>
            float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static bool IsPowerOfTwo(ushort v) => v > 0 && (v & (v - 1)) == 0;
    }
}
