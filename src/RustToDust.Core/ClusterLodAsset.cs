using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;

namespace RustToDust.Core
{
    public readonly record struct ClodHeader(
        uint Magic,
        uint Version,
        uint Flags,
        uint ClusterCount,
        uint PageCount,
        uint PinnedPageCount,
        uint PageMaxBytes,
        ushort MaxClusterVerts,
        ushort MaxClusterTris,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        uint RootClusterCount,
        byte MaxLodLevel,
        byte VertexStride,
        ushort MaterialCount)
    {
        public bool HasZlibPages => (Flags & ClusterLodAsset.FlagZlibPages) != 0;
        public bool SourceWindingCcw => (Flags & ClusterLodAsset.FlagSourceWindingCcw) != 0;
    }

    public readonly record struct ClodPageDesc(
        ulong FileOffset,
        uint CompressedBytes,
        uint UncompressedBytes,
        uint FirstClusterIndex,
        ushort ClusterCount,
        ushort Flags,
        uint UncompressedCrc32,
        uint MaxLodInPage)
    {
        public bool IsPinnedRoot => (Flags & ClusterLodAsset.PageFlagPinnedRoot) != 0;
        public bool IsCompressed => (Flags & ClusterLodAsset.PageFlagCompressed) != 0;
    }

    public readonly record struct ClodCluster(
        Vector3 SphereCenter,
        float SphereRadius,
        float Error,
        float ParentError,
        Vector3 ParentSphereCenter,
        float ParentSphereRadius,
        ushort PageId,
        ushort PageDataOffset,
        byte VertexCount,
        byte TriangleCount,
        byte LodLevel,
        byte MaterialId)
    {
        public bool IsRoot => float.IsPositiveInfinity(ParentError);
        public int GetVertexBytes(int vertexStride) => VertexCount * vertexStride;
        public int IndexBytes => TriangleCount * 3;
    }

    public readonly record struct ClodDecodedVertex(
        Vector3 Position,
        Vector3 Normal,
        Vector2 Uv,
        byte Attr0,
        byte Attr1,
        byte Attr2,
        byte Attr3)
    {
        public uint AttrRgba => (uint)(Attr0 | (Attr1 << 8) | (Attr2 << 16) | (Attr3 << 24));
    }

    public readonly record struct ClodDecodedVertex24(
        Vector3 Position,
        Vector3 Normal,
        Vector2 Uv,
        byte ZoneIndex,
        byte PalRaw,
        byte EdgeWearAo,
        byte LocalSlot,
        uint BuildingId,
        ushort PackedRoofRgb555,
        ushort Reserved);

    public readonly record struct ClodTileBounds(
        Vector3 BoundsMin,
        Vector3 BoundsMax);

    /// <summary>
    /// Single-authority 22-bit kit attribute packing inside <c>ClodVertex24</c> (<c>palRaw</c> + <c>reserved</c>).
    /// <list type="bullet">
    /// <item><description><c>reserved</c> bit 15 (<c>0x8000</c>) = <c>isKit</c> (0 on RCGA -> identical to v2, <c>reserved == 0</c>).</description></item>
    /// <item><description>When <c>isKit == 1</c>: <c>palRaw = kitSlot(0..4) | (isCivic &lt;&lt; 5) | (facadeStyle &lt;&lt; 6)</c>;
    /// <c>reserved = wallPal(0..4) | (shutterPal &lt;&lt; 5) | (awningChoice &lt;&lt; 10) | (1 &lt;&lt; 15)</c>; <c>packedRoofRgb555 = 0</c>.</description></item>
    /// </list>
    /// </summary>
    public static class ClodKitVertexAttrs
    {
        public const ushort IsKitMask = 0x8000;
        public const byte WindowGlassSlot = 11;

        public static bool IsKit(ushort reserved) => (reserved & IsKitMask) != 0;

        public static byte GetKitSlot(byte palRaw) => (byte)(palRaw & 31);

        public static bool IsKitWindowGlass(byte palRaw, ushort reserved) =>
            IsKit(reserved) && GetKitSlot(palRaw) == WindowGlassSlot;

        public static void Pack(
            bool isKit,
            byte kitSlot,
            bool isCivic,
            ConstructiveFacadeStyle facadeStyle,
            byte wallPal,
            byte shutterPal,
            byte awningChoice,
            out byte palRaw,
            out ushort reserved)
        {
            palRaw = (byte)((kitSlot & 31) | ((isCivic ? 1 : 0) << 5) | (((int)facadeStyle & 3) << 6));
            if (!isKit)
            {
                reserved = 0;
                return;
            }

            reserved = (ushort)(
                (wallPal & 31) |
                ((shutterPal & 31) << 5) |
                ((awningChoice & 7) << 10) |
                IsKitMask);
        }

        public static void Unpack(
            byte palRaw,
            ushort reserved,
            out bool isKit,
            out byte kitSlot,
            out bool isCivic,
            out ConstructiveFacadeStyle facadeStyle,
            out byte wallPal,
            out byte shutterPal,
            out byte awningChoice)
        {
            isKit = (reserved & IsKitMask) != 0;
            kitSlot = (byte)(palRaw & 31);
            isCivic = ((palRaw >> 5) & 1) != 0;
            facadeStyle = (ConstructiveFacadeStyle)((palRaw >> 6) & 3);
            if (!isKit)
            {
                wallPal = 0;
                shutterPal = 0;
                awningChoice = 0;
                return;
            }

            wallPal = (byte)(reserved & 31);
            shutterPal = (byte)((reserved >> 5) & 31);
            awningChoice = (byte)((reserved >> 10) & 7);
        }
    }

    /// <summary>
    /// Pure-C# reader, screen-error DAG cut selector, resident-fallback cut selector,
    /// zero-copy page slicer, and CPU vertex decoder for <c>.clod</c> v1/v2/v3 cluster-LOD assets.
    /// Zero Godot dependencies and zero external NuGet dependencies.
    /// </summary>
    public sealed class ClusterLodAsset
    {
        public const uint Magic = 0x444F4C43u; // "CLOD"
        public const uint FormatVersion = 1u;
        public const uint FormatVersion2 = 2u;
        public const uint FormatVersion3 = 3u;
        public const int HeaderBytes = 64;
        public const int PageEntryBytes = 32;
        public const int ClusterEntryBytes = 48;
        public const int TileBoundsEntryBytes = 32;
        public const int Vertex16Stride = 16;
        public const int Vertex24Stride = 24;

        public const uint FlagZlibPages = 1u << 0;
        public const uint FlagSourceWindingCcw = 1u << 2;

        public const ushort PageFlagPinnedRoot = 0x0001;
        public const ushort PageFlagCompressed = 0x0002;
        public const uint InvalidGroupIndex = 0xFFFFFFFFu;

        private readonly ClodPageDesc[] _pages;
        private readonly ClodPageBounds[] _pageBounds;
        private readonly ClodCluster[] _clusters;
        private readonly ClodTileBounds[] _tileBounds;
        private readonly byte[][] _pinnedPages;
        private readonly string? _sourcePath;
        private readonly byte[]? _retainedFileBytes;
        private readonly DagGroup[] _groupsTopDown;
        private readonly uint[] _clusterParentGroupIdx;
        private readonly uint[] _clusterOwnGroupIdx;

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private readonly struct DagGroupKey : IEquatable<DagGroupKey>
        {
            public readonly byte MaterialId;
            public readonly byte ParentLodLevel;
            public readonly int Cx;
            public readonly int Cy;
            public readonly int Cz;
            public readonly int R;
            public readonly int Err;

            public DagGroupKey(byte materialId, byte parentLodLevel, Vector3 center, float radius, float error)
            {
                MaterialId = materialId;
                ParentLodLevel = parentLodLevel;
                Cx = BitConverter.SingleToInt32Bits(center.X);
                Cy = BitConverter.SingleToInt32Bits(center.Y);
                Cz = BitConverter.SingleToInt32Bits(center.Z);
                R = BitConverter.SingleToInt32Bits(radius);
                Err = BitConverter.SingleToInt32Bits(error);
            }

            public bool Equals(DagGroupKey other) =>
                MaterialId == other.MaterialId &&
                ParentLodLevel == other.ParentLodLevel &&
                Cx == other.Cx &&
                Cy == other.Cy &&
                Cz == other.Cz &&
                R == other.R &&
                Err == other.Err;

            public override bool Equals(object? obj) => obj is DagGroupKey other && Equals(other);

            public override int GetHashCode() =>
                HashCode.Combine(MaterialId, ParentLodLevel, Cx, Cy, Cz, R, Err);
        }

        private readonly struct DagGroup
        {
            public readonly byte ParentLodLevel;
            public readonly Vector3 SphereCenter;
            public readonly float SphereRadius;
            public readonly float Error;
            public readonly int[] Parents;
            public readonly int[] Children;

            public DagGroup(
                byte parentLodLevel,
                Vector3 sphereCenter,
                float sphereRadius,
                float error,
                int[] parents,
                int[] children)
            {
                ParentLodLevel = parentLodLevel;
                SphereCenter = sphereCenter;
                SphereRadius = sphereRadius;
                Error = error;
                Parents = parents;
                Children = children;
            }
        }

        private ClusterLodAsset(
            ClodHeader header,
            ClodPageDesc[] pages,
            ClodPageBounds[] pageBounds,
            ClodCluster[] clusters,
            ClodTileBounds[] tileBounds,
            byte[][] pinnedPages,
            string? sourcePath,
            byte[]? retainedFileBytes,
            DagGroup[] groupsTopDown,
            uint[] clusterParentGroupIdx,
            uint[] clusterOwnGroupIdx)
        {
            Header = header;
            _pages = pages;
            _pageBounds = pageBounds;
            _clusters = clusters;
            _tileBounds = tileBounds;
            _pinnedPages = pinnedPages;
            _sourcePath = sourcePath;
            _retainedFileBytes = retainedFileBytes;
            _groupsTopDown = groupsTopDown;
            _clusterParentGroupIdx = clusterParentGroupIdx;
            _clusterOwnGroupIdx = clusterOwnGroupIdx;
        }

        public ClodHeader Header { get; }
        public ReadOnlySpan<ClodPageDesc> Pages => _pages;
        public ReadOnlySpan<ClodPageBounds> PageBounds => _pageBounds;
        public ReadOnlySpan<ClodCluster> Clusters => _clusters;
        public ReadOnlySpan<ClodTileBounds> TileBounds => _tileBounds;
        public int PageCount => _pages.Length;
        public int ClusterCount => _clusters.Length;
        public int PinnedPageCount => _pinnedPages.Length;
        public int DagGroupCount => _groupsTopDown.Length;
        public int PageBitsetWordCount => Math.Max(1, (_pages.Length + 31) >> 5);
        public int GroupBitsetWordCount => Math.Max(1, (_groupsTopDown.Length + 31) >> 5);
        public ReadOnlySpan<uint> ClusterParentGroupIndices => _clusterParentGroupIdx;
        public ReadOnlySpan<uint> ClusterOwnGroupIndices => _clusterOwnGroupIdx;
        public string? SourcePath => _sourcePath;

        public ref readonly ClodPageDesc GetPageDesc(int pageId) => ref _pages[pageId];
        public ref readonly ClodPageBounds GetPageBounds(int pageId) => ref _pageBounds[pageId];
        public float GetPageDistanceToCamera(int pageId, Vector3 camPos) => _pageBounds[pageId].DistanceToCamera(camPos);
        public ref readonly ClodCluster GetCluster(int clusterIndex) => ref _clusters[clusterIndex];

        public ReadOnlySpan<byte> GetPinnedPageBytes(ushort pageId)
        {
            if (pageId >= _pinnedPages.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(pageId), $"Page {pageId} is not a pinned root page (PinnedPageCount={_pinnedPages.Length}).");
            }
            return _pinnedPages[pageId];
        }

        public static ClusterLodAsset Open(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path must be non-empty.", nameof(path));
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return OpenInternal(fs, path, retainAllBytes: false);
        }

        public static ClusterLodAsset Open(Stream stream, string sourceName = "<stream>", bool retainBytesForPaging = true)
        {
            if (stream is null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            return OpenInternal(stream, sourceName, retainAllBytes: retainBytesForPaging);
        }

        private static ClusterLodAsset OpenInternal(Stream stream, string sourceName, bool retainAllBytes)
        {
            if (!stream.CanRead)
            {
                throw new InvalidDataException($"Stream '{sourceName}' is not readable.");
            }

            byte[]? retained = null;
            Stream src = stream;
            long fileLength;

            if (retainAllBytes || !stream.CanSeek)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                retained = ms.ToArray();
                src = new MemoryStream(retained, writable: false);
                fileLength = retained.Length;
            }
            else
            {
                src.Position = 0;
                fileLength = src.Length;
            }

            try
            {
                if (fileLength < HeaderBytes)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' too small ({fileLength} bytes).");
                }

                Span<byte> hdrBuf = stackalloc byte[HeaderBytes];
                ReadExact(src, hdrBuf, sourceName);

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(0, 4));
                if (magic != Magic)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid magic 0x{magic:X8}.");
                }

                uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(4, 4));
                if (version is not (FormatVersion or FormatVersion2 or FormatVersion3))
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' unsupported version {version}.");
                }

                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(8, 4));
                uint clusterCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(12, 4));
                uint pageCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(16, 4));
                uint pinnedPageCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(20, 4));
                uint pageMaxBytes = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(24, 4));
                ushort maxClusterVerts = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(28, 2));
                ushort maxClusterTris = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(30, 2));
                var boundsMin = ReadVec3(hdrBuf.Slice(32, 12));
                var boundsMax = ReadVec3(hdrBuf.Slice(44, 12));
                uint rootClusterCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.Slice(56, 4));
                byte maxLodLevel = hdrBuf[60];
                byte vertexStride = version == FormatVersion ? (byte)Vertex16Stride : hdrBuf[61];
                ushort materialCount = BinaryPrimitives.ReadUInt16LittleEndian(hdrBuf.Slice(62, 2));

                if (version == FormatVersion3)
                {
                    if (vertexStride != Vertex24Stride)
                    {
                        throw new InvalidDataException($"CLOD v3 '{sourceName}' requires VertexStride {Vertex24Stride} (got {vertexStride}).");
                    }
                    if (materialCount == 0 || materialCount > 256)
                    {
                        throw new InvalidDataException($"CLOD v3 '{sourceName}' invalid TileBounds count {materialCount} (expected 1..256).");
                    }
                }
                else if (vertexStride != Vertex16Stride && vertexStride != Vertex24Stride)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' unsupported VertexStride {vertexStride}.");
                }

                if (clusterCountU == 0 || clusterCountU > int.MaxValue / ClusterEntryBytes)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid ClusterCount {clusterCountU}.");
                }
                if (pageCountU == 0 || pageCountU > 65535u)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid PageCount {pageCountU}.");
                }
                if (pinnedPageCountU == 0 || pinnedPageCountU > pageCountU)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid PinnedPageCount {pinnedPageCountU} (PageCount={pageCountU}).");
                }
                if (pageMaxBytes == 0 || pageMaxBytes > 65536u)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid PageMaxBytes {pageMaxBytes}.");
                }
                if (maxClusterVerts == 0 || maxClusterVerts > 64 || maxClusterTris == 0 || maxClusterTris > 124)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid cluster limits ({maxClusterVerts}v, {maxClusterTris}t).");
                }
                if (rootClusterCountU == 0 || rootClusterCountU > clusterCountU)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid RootClusterCount {rootClusterCountU}.");
                }
                if (!IsFiniteVec3(boundsMin) || !IsFiniteVec3(boundsMax) ||
                    boundsMin.X > boundsMax.X || boundsMin.Y > boundsMax.Y || boundsMin.Z > boundsMax.Z)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' invalid bounds {boundsMin}..{boundsMax}.");
                }

                long pageTableBytes = (long)pageCountU * PageEntryBytes;
                long clusterTableBytes = (long)clusterCountU * ClusterEntryBytes;
                long tileTableBytes = version == FormatVersion3 ? (long)materialCount * TileBoundsEntryBytes : 0L;
                long tablesEnd = HeaderBytes + pageTableBytes + clusterTableBytes + tileTableBytes;
                if (tablesEnd > fileLength)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' truncated tables ({tablesEnd} > {fileLength}).");
                }

                var header = new ClodHeader(
                    magic, version, flags,
                    clusterCountU, pageCountU, pinnedPageCountU,
                    pageMaxBytes, maxClusterVerts, maxClusterTris,
                    boundsMin, boundsMax,
                    rootClusterCountU, maxLodLevel, vertexStride, materialCount);

                // Read PageTable
                byte[] ptBuf = new byte[pageTableBytes];
                ReadExact(src, ptBuf, sourceName);
                var pages = new ClodPageDesc[pageCountU];
                for (int i = 0; i < pages.Length; i++)
                {
                    ReadOnlySpan<byte> s = ptBuf.AsSpan(i * PageEntryBytes, PageEntryBytes);
                    ulong fileOffset = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(0, 8));
                    uint compBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4));
                    uint uncompBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(12, 4));
                    uint firstCluster = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(16, 4));
                    ushort cCount = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(20, 2));
                    ushort pFlags = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(22, 2));
                    uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(24, 4));
                    uint maxLodInPage = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(28, 4));

                    bool isPinned = (pFlags & PageFlagPinnedRoot) != 0;
                    bool isComp = (pFlags & PageFlagCompressed) != 0;

                    if (i < pinnedPageCountU && !isPinned)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' pinned page {i} missing PINNED_ROOT flag.");
                    }
                    if (i >= pinnedPageCountU && isPinned)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' non-pinned page {i} has PINNED_ROOT flag.");
                    }
                    if (uncompBytes == 0 || uncompBytes > pageMaxBytes)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' page {i} invalid UncompressedBytes {uncompBytes}.");
                    }
                    if (compBytes == 0 || (!isComp && compBytes != uncompBytes))
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' page {i} invalid CompressedBytes {compBytes}.");
                    }
                    if (fileOffset < (ulong)tablesEnd || fileOffset > (ulong)fileLength || compBytes > (ulong)fileLength - fileOffset)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' page {i} payload out of file bounds.");
                    }
                    if ((ulong)firstCluster + cCount > clusterCountU)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' page {i} cluster range out of bounds.");
                    }

                    pages[i] = new ClodPageDesc(fileOffset, compBytes, uncompBytes, firstCluster, cCount, pFlags, crc32, maxLodInPage);
                }

                // Read ClusterTable
                byte[] ctBuf = new byte[clusterTableBytes];
                ReadExact(src, ctBuf, sourceName);
                var clusters = new ClodCluster[clusterCountU];
                uint countedRoots = 0;

                for (int i = 0; i < clusters.Length; i++)
                {
                    ReadOnlySpan<byte> s = ctBuf.AsSpan(i * ClusterEntryBytes, ClusterEntryBytes);
                    var center = ReadVec3(s.Slice(0, 12));
                    float radius = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(12, 4));
                    float error = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(16, 4));
                    float parentError = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(20, 4));
                    var pCenter = ReadVec3(s.Slice(24, 12));
                    float pRadius = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(36, 4));
                    ushort pageId = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(40, 2));
                    ushort pageOff = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(42, 2));
                    byte vCnt = s[44];
                    byte tCnt = s[45];
                    byte lod = s[46];
                    byte matId = s[47];

                    if (!IsFiniteVec3(center) || !float.IsFinite(radius) || radius < 0f ||
                        !IsFiniteVec3(pCenter) || !float.IsFinite(pRadius) || pRadius < 0f)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has non-finite sphere bounds.");
                    }
                    if (!float.IsFinite(error) || error < 0f)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid Error {error}.");
                    }
                    if (float.IsNaN(parentError) || float.IsNegativeInfinity(parentError) || parentError < error)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid ParentError {parentError} < Error {error}.");
                    }
                    if (vCnt == 0 || vCnt > maxClusterVerts || tCnt == 0 || tCnt > maxClusterTris)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} has invalid counts ({vCnt}v, {tCnt}t).");
                    }
                    if (pageId >= pageCountU)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} PageId {pageId} >= PageCount {pageCountU}.");
                    }
                    if (version == FormatVersion3 && matId >= materialCount)
                    {
                        throw new InvalidDataException($"CLOD v3 '{sourceName}' cluster {i} tileIdx {matId} >= TileBounds count {materialCount}.");
                    }
                    if ((pageOff & 15) != 0)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} PageDataOffset {pageOff} is not 16-byte aligned.");
                    }
                    int endOff = pageOff + vCnt * vertexStride + tCnt * 3;
                    if (endOff > (int)pages[pageId].UncompressedBytes)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' cluster {i} payload overflows page {pageId}.");
                    }

                    bool isRoot = float.IsPositiveInfinity(parentError);
                    if (isRoot)
                    {
                        countedRoots++;
                        if (pageId >= pinnedPageCountU)
                        {
                            throw new InvalidDataException($"CLOD '{sourceName}' root cluster {i} resides in non-pinned page {pageId}.");
                        }
                    }

                    clusters[i] = new ClodCluster(center, radius, error, parentError, pCenter, pRadius, pageId, pageOff, vCnt, tCnt, lod, matId);
                }

                if (countedRoots != rootClusterCountU)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' root cluster count mismatch ({countedRoots} != {rootClusterCountU}).");
                }

                // Read per-tile quantization bounds table for v3
                ClodTileBounds[] tileBounds;
                if (version == FormatVersion3)
                {
                    byte[] tbBuf = new byte[tileTableBytes];
                    ReadExact(src, tbBuf, sourceName);
                    tileBounds = new ClodTileBounds[materialCount];
                    for (int i = 0; i < materialCount; i++)
                    {
                        ReadOnlySpan<byte> s = tbBuf.AsSpan(i * TileBoundsEntryBytes, TileBoundsEntryBytes);
                        var tMin = ReadVec3(s.Slice(0, 12));
                        var tMax = ReadVec3(s.Slice(16, 12));
                        if (!IsFiniteVec3(tMin) || !IsFiniteVec3(tMax) ||
                            tMin.X > tMax.X || tMin.Y > tMax.Y || tMin.Z > tMax.Z)
                        {
                            throw new InvalidDataException($"CLOD v3 '{sourceName}' invalid TileBounds[{i}] {tMin}..{tMax}.");
                        }
                        tileBounds[i] = new ClodTileBounds(tMin, tMax);
                    }
                }
                else
                {
                    tileBounds = Array.Empty<ClodTileBounds>();
                }

                // Pre-load & CRC-32 verify pinned root pages
                var pinnedPages = new byte[pinnedPageCountU][];
                for (int pi = 0; pi < pinnedPages.Length; pi++)
                {
                    pinnedPages[pi] = ReadAndVerifyPage(src, in pages[pi], pi, sourceName);
                }

                DagGroup[] groupsTopDown = BuildDagGroups(clusters, out uint[] clusterParentGroupIdx, out uint[] clusterOwnGroupIdx);
                ClodPageBounds[] pageBounds = ComputePageBounds(pages.Length, clusters);

                return new ClusterLodAsset(
                    header,
                    pages,
                    pageBounds,
                    clusters,
                    tileBounds,
                    pinnedPages,
                    retainAllBytes ? null : sourceName,
                    retained,
                    groupsTopDown,
                    clusterParentGroupIdx,
                    clusterOwnGroupIdx);
            }
            finally
            {
                if (!ReferenceEquals(src, stream))
                {
                    src.Dispose();
                }
            }
        }

        public byte[] ReadPage(ushort pageId)
        {
            if (pageId >= _pages.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(pageId));
            }
            if (pageId < _pinnedPages.Length)
            {
                return _pinnedPages[pageId];
            }
            if (_retainedFileBytes is not null)
            {
                using var ms = new MemoryStream(_retainedFileBytes, writable: false);
                return ReadAndVerifyPage(ms, in _pages[pageId], pageId, "<memory>");
            }
            if (_sourcePath is not null)
            {
                using var fs = new FileStream(_sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ReadAndVerifyPage(fs, in _pages[pageId], pageId, _sourcePath);
            }
            throw new InvalidOperationException("Asset was opened from a non-retained stream; use ReadPage(Stream, ushort).");
        }

        public byte[] ReadPage(Stream stream, ushort pageId, string sourceName = "<stream>")
        {
            if (stream is null) throw new ArgumentNullException(nameof(stream));
            if (pageId >= _pages.Length) throw new ArgumentOutOfRangeException(nameof(pageId));
            if (pageId < _pinnedPages.Length) return _pinnedPages[pageId];
            return ReadAndVerifyPage(stream, in _pages[pageId], pageId, sourceName);
        }

        public static float ProjectSphereErrorPx(
            Vector3 sphereCenter,
            float sphereRadius,
            float error,
            Vector3 camPos,
            float pxPerMeterAtUnitDist,
            float nearPlaneM = 0.05f)
        {
            if (error <= 0f)
            {
                return 0f;
            }
            if (float.IsPositiveInfinity(error))
            {
                return float.PositiveInfinity;
            }
            float dist = Vector3.Distance(camPos, sphereCenter) - sphereRadius;
            float denom = MathF.Max(dist, nearPlaneM);
            return (error / denom) * pxPerMeterAtUnitDist;
        }

        public void SelectCut(Func<Vector3, float, float, bool> isErrorAcceptable, List<int> outClusters)
        {
            if (isErrorAcceptable is null) throw new ArgumentNullException(nameof(isErrorAcceptable));
            if (outClusters is null) throw new ArgumentNullException(nameof(outClusters));
            outClusters.Clear();

            for (int i = 0; i < _clusters.Length; i++)
            {
                ref readonly var c = ref _clusters[i];
                bool selfOk = isErrorAcceptable(c.SphereCenter, c.SphereRadius, c.Error);
                if (!selfOk)
                {
                    continue;
                }
                bool parentOk = !c.IsRoot && isErrorAcceptable(c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError);
                if (!parentOk)
                {
                    outClusters.Add(i);
                }
            }
        }

        public void SelectScreenErrorCut(
            Vector3 camPos,
            float pxPerMeterAtUnitDist,
            float maxScreenErrorPx,
            List<int> outClusters,
            float nearPlaneM = 0.05f)
        {
            if (outClusters is null) throw new ArgumentNullException(nameof(outClusters));
            outClusters.Clear();

            for (int i = 0; i < _clusters.Length; i++)
            {
                ref readonly var c = ref _clusters[i];
                if (ProjectSphereErrorPx(c.SphereCenter, c.SphereRadius, c.Error, camPos, pxPerMeterAtUnitDist, nearPlaneM) > maxScreenErrorPx)
                {
                    continue;
                }
                if (c.IsRoot || ProjectSphereErrorPx(c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError, camPos, pxPerMeterAtUnitDist, nearPlaneM) > maxScreenErrorPx)
                {
                    outClusters.Add(i);
                }
            }
        }

        public static bool IsSphereInFrustum(Vector3 center, float radius, ReadOnlySpan<Vector4> frustumPlanes)
        {
            for (int i = 0; i < frustumPlanes.Length; i++)
            {
                Vector4 p = frustumPlanes[i];
                if (p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W < -radius)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Selects a zero-hole, non-overlapping cluster cut where every emitted cluster resides in a
        /// resident page (<paramref name="isPageResident"/>). When a desired refinement group has any
        /// non-resident child page, its resident parent clusters stay selected and the missing child
        /// page IDs are appended (deduplicated, sorted nearest-to-camera first) to <paramref name="outMissingPages"/>.
        /// When <paramref name="frustumPlanes"/> is non-empty (typically 6 planes), DAG refinement is
        /// restricted to frustum-visible groups so off-screen geometry never consumes page cache slots.
        /// When <paramref name="outRequiredPrefixPages"/> is provided, every resident page in the active
        /// cut or its prefix-resident ancestor chain is appended (deduplicated) so callers can protect
        /// required ancestor pages from LRU eviction.
        /// </summary>
        public void SelectResidentCut(
            Vector3 camPos,
            float pxPerMeterAtUnitDist,
            float maxScreenErrorPx,
            Func<ushort, bool> isPageResident,
            List<int> outClusters,
            List<ushort> outMissingPages,
            float nearPlaneM = 0.05f,
            ReadOnlySpan<Vector4> frustumPlanes = default,
            List<ushort>? outRequiredPrefixPages = null,
            float maxRefineDistM = float.PositiveInfinity)
        {
            if (isPageResident is null) throw new ArgumentNullException(nameof(isPageResident));
            if (outClusters is null) throw new ArgumentNullException(nameof(outClusters));
            if (outMissingPages is null) throw new ArgumentNullException(nameof(outMissingPages));

            outClusters.Clear();
            outMissingPages.Clear();
            outRequiredPrefixPages?.Clear();

            bool useFrustum = frustumPlanes.Length > 0;
            bool useMaxDist = float.IsFinite(maxRefineDistM);
            bool[] active = ArrayPool<bool>.Shared.Rent(_clusters.Length);
            bool[] missingMarked = ArrayPool<bool>.Shared.Rent(_pages.Length);
            float[] missingMinDistSq = ArrayPool<float>.Shared.Rent(_pages.Length);
            bool[]? prefixMarked = outRequiredPrefixPages is not null ? ArrayPool<bool>.Shared.Rent(_pages.Length) : null;
            try
            {
                Array.Clear(active, 0, _clusters.Length);
                Array.Clear(missingMarked, 0, _pages.Length);
                Array.Fill(missingMinDistSq, float.PositiveInfinity, 0, _pages.Length);
                if (prefixMarked is not null)
                {
                    Array.Clear(prefixMarked, 0, _pages.Length);
                }

                for (int i = 0; i < _clusters.Length; i++)
                {
                    if (_clusters[i].IsRoot)
                    {
                        active[i] = true;
                        if (prefixMarked is not null)
                        {
                            ushort rPid = _clusters[i].PageId;
                            if (!prefixMarked[rPid])
                            {
                                prefixMarked[rPid] = true;
                                outRequiredPrefixPages!.Add(rPid);
                            }
                        }
                    }
                }

                for (int gi = 0; gi < _groupsTopDown.Length; gi++)
                {
                    ref readonly var g = ref _groupsTopDown[gi];

                    bool allParentsActive = true;
                    for (int pi = 0; pi < g.Parents.Length; pi++)
                    {
                        if (!active[g.Parents[pi]])
                        {
                            allParentsActive = false;
                            break;
                        }
                    }
                    if (!allParentsActive)
                    {
                        continue;
                    }

                    if (useFrustum && !IsSphereInFrustum(g.SphereCenter, g.SphereRadius, frustumPlanes))
                    {
                        continue;
                    }

                    Vector3 dVec = g.SphereCenter - camPos;
                    float gDist = MathF.Max(0f, dVec.Length() - g.SphereRadius);
                    if (useMaxDist && gDist > maxRefineDistM)
                    {
                        continue;
                    }

                    float projErr = ProjectSphereErrorPx(g.SphereCenter, g.SphereRadius, g.Error, camPos, pxPerMeterAtUnitDist, nearPlaneM);
                    if (projErr <= maxScreenErrorPx)
                    {
                        continue;
                    }

                    float gDistSq = gDist * gDist;

                    bool allChildrenResident = true;
                    for (int ci = 0; ci < g.Children.Length; ci++)
                    {
                        ushort pid = _clusters[g.Children[ci]].PageId;
                        if (!isPageResident(pid))
                        {
                            allChildrenResident = false;
                            if (gDistSq < missingMinDistSq[pid])
                            {
                                missingMinDistSq[pid] = gDistSq;
                            }
                            if (!missingMarked[pid])
                            {
                                missingMarked[pid] = true;
                                outMissingPages.Add(pid);
                            }
                        }
                    }

                    if (!allChildrenResident)
                    {
                        continue;
                    }

                    for (int pi = 0; pi < g.Parents.Length; pi++)
                    {
                        active[g.Parents[pi]] = false;
                    }
                    for (int ci = 0; ci < g.Children.Length; ci++)
                    {
                        int cIdx = g.Children[ci];
                        active[cIdx] = true;
                        if (prefixMarked is not null)
                        {
                            ushort cPid = _clusters[cIdx].PageId;
                            if (!prefixMarked[cPid])
                            {
                                prefixMarked[cPid] = true;
                                outRequiredPrefixPages!.Add(cPid);
                            }
                        }
                    }
                }

                // Sort missing pages nearest-to-camera first so foreground LOD 0 pages always win under tight cache budgets
                if (outMissingPages.Count > 1)
                {
                    outMissingPages.Sort((a, b) =>
                    {
                        int cmp = missingMinDistSq[a].CompareTo(missingMinDistSq[b]);
                        return cmp != 0 ? cmp : a.CompareTo(b);
                    });
                }

                for (int i = 0; i < _clusters.Length; i++)
                {
                    if (active[i])
                    {
                        outClusters.Add(i);
                    }
                }
            }
            finally
            {
                ArrayPool<bool>.Shared.Return(active);
                ArrayPool<bool>.Shared.Return(missingMarked);
                ArrayPool<float>.Shared.Return(missingMinDistSq);
                if (prefixMarked is not null)
                {
                    ArrayPool<bool>.Shared.Return(prefixMarked);
                }
            }
        }

        public void GetClusterRawSlices(
            ReadOnlySpan<byte> pageBytes,
            in ClodCluster c,
            out ReadOnlySpan<byte> rawVerts,
            out ReadOnlySpan<byte> rawTrisU8)
        {
            int vOff = c.PageDataOffset;
            int vLen = c.VertexCount * Header.VertexStride;
            int iOff = vOff + vLen;
            int iLen = c.TriangleCount * 3;
            if (iOff + iLen > pageBytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(c), "Cluster raw slice exceeds page buffer length.");
            }
            rawVerts = pageBytes.Slice(vOff, vLen);
            rawTrisU8 = pageBytes.Slice(iOff, iLen);
        }

        public void DecodeCluster(
            ReadOnlySpan<byte> pageBytes,
            in ClodCluster c,
            Span<ClodDecodedVertex> outVerts,
            Span<byte> outTris)
        {
            if (Header.VertexStride != Vertex16Stride)
            {
                throw new InvalidOperationException($"DecodeCluster requires VertexStride == {Vertex16Stride} (got {Header.VertexStride}); use DecodeCluster24.");
            }
            if (outVerts.Length < c.VertexCount)
            {
                throw new ArgumentException($"outVerts length {outVerts.Length} < VertexCount {c.VertexCount}.", nameof(outVerts));
            }
            int idxCount = c.TriangleCount * 3;
            if (outTris.Length < idxCount)
            {
                throw new ArgumentException($"outTris length {outTris.Length} < IndexCount {idxCount}.", nameof(outTris));
            }

            GetClusterRawSlices(pageBytes, in c, out var rawVerts, out var rawTris);

            Vector3 bMin;
            Vector3 bSpan;
            if (Header.Version == FormatVersion3)
            {
                ref readonly var tb = ref _tileBounds[c.MaterialId];
                bMin = tb.BoundsMin;
                bSpan = tb.BoundsMax - tb.BoundsMin;
            }
            else
            {
                bMin = Header.BoundsMin;
                bSpan = Header.BoundsMax - Header.BoundsMin;
            }
            const float invU16 = 1f / 65535f;

            for (int i = 0; i < c.VertexCount; i++)
            {
                ReadOnlySpan<byte> v = rawVerts.Slice(i * Vertex16Stride, Vertex16Stride);
                ushort qx = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(0, 2));
                ushort qy = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(2, 2));
                ushort qz = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(4, 2));
                sbyte octX = unchecked((sbyte)v[6]);
                sbyte octY = unchecked((sbyte)v[7]);
                ushort hu = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(8, 2));
                ushort hv = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(10, 2));

                var pos = new Vector3(
                    bMin.X + qx * invU16 * bSpan.X,
                    bMin.Y + qy * invU16 * bSpan.Y,
                    bMin.Z + qz * invU16 * bSpan.Z);
                var nrm = DecodeOctNormal(octX, octY);
                var uv = new Vector2(
                    (float)BitConverter.UInt16BitsToHalf(hu),
                    (float)BitConverter.UInt16BitsToHalf(hv));

                outVerts[i] = new ClodDecodedVertex(pos, nrm, uv, v[12], v[13], v[14], v[15]);
            }

            for (int i = 0; i < rawTris.Length; i++)
            {
                byte idx = rawTris[i];
                if (idx >= c.VertexCount)
                {
                    throw new InvalidDataException($"CLOD cluster local triangle index {idx} >= VertexCount {c.VertexCount}.");
                }
                outTris[i] = idx;
            }
        }

        public void DecodeCluster24(
            ReadOnlySpan<byte> pageBytes,
            in ClodCluster c,
            Span<ClodDecodedVertex24> outVerts,
            Span<byte> outTris)
        {
            if (Header.VertexStride != Vertex24Stride)
            {
                throw new InvalidOperationException($"DecodeCluster24 requires VertexStride == {Vertex24Stride} (got {Header.VertexStride}); use DecodeCluster.");
            }
            if (outVerts.Length < c.VertexCount)
            {
                throw new ArgumentException($"outVerts length {outVerts.Length} < VertexCount {c.VertexCount}.", nameof(outVerts));
            }
            int idxCount = c.TriangleCount * 3;
            if (outTris.Length < idxCount)
            {
                throw new ArgumentException($"outTris length {outTris.Length} < IndexCount {idxCount}.", nameof(outTris));
            }

            GetClusterRawSlices(pageBytes, in c, out var rawVerts, out var rawTris);

            Vector3 bMin;
            Vector3 bSpan;
            if (Header.Version == FormatVersion3)
            {
                ref readonly var tb = ref _tileBounds[c.MaterialId];
                bMin = tb.BoundsMin;
                bSpan = tb.BoundsMax - tb.BoundsMin;
            }
            else
            {
                bMin = Header.BoundsMin;
                bSpan = Header.BoundsMax - Header.BoundsMin;
            }
            const float invU16 = 1f / 65535f;

            for (int i = 0; i < c.VertexCount; i++)
            {
                ReadOnlySpan<byte> v = rawVerts.Slice(i * Vertex24Stride, Vertex24Stride);
                ushort qx = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(0, 2));
                ushort qy = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(2, 2));
                ushort qz = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(4, 2));
                sbyte octX = unchecked((sbyte)v[6]);
                sbyte octY = unchecked((sbyte)v[7]);
                ushort hu = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(8, 2));
                ushort hv = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(10, 2));
                byte zoneIndex = v[12];
                byte palRaw = v[13];
                byte edgeWearAo = v[14];
                byte localSlot = v[15];
                uint buildingId = BinaryPrimitives.ReadUInt32LittleEndian(v.Slice(16, 4));
                ushort packedRoofRgb555 = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(20, 2));
                ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(v.Slice(22, 2));

                var pos = new Vector3(
                    bMin.X + qx * invU16 * bSpan.X,
                    bMin.Y + qy * invU16 * bSpan.Y,
                    bMin.Z + qz * invU16 * bSpan.Z);
                var nrm = DecodeOctNormal(octX, octY);
                var uv = new Vector2(
                    (float)BitConverter.UInt16BitsToHalf(hu),
                    (float)BitConverter.UInt16BitsToHalf(hv));

                outVerts[i] = new ClodDecodedVertex24(
                    pos, nrm, uv,
                    zoneIndex, palRaw, edgeWearAo, localSlot,
                    buildingId, packedRoofRgb555, reserved);
            }

            for (int i = 0; i < rawTris.Length; i++)
            {
                byte idx = rawTris[i];
                if (idx >= c.VertexCount)
                {
                    throw new InvalidDataException($"CLOD cluster local triangle index {idx} >= VertexCount {c.VertexCount}.");
                }
                outTris[i] = idx;
            }
        }

        public static Vector3 DecodeOctNormal(sbyte qx, sbyte qy)
        {
            float ox = Math.Clamp(qx / 127f, -1f, 1f);
            float oy = Math.Clamp(qy / 127f, -1f, 1f);
            float nz = 1f - MathF.Abs(ox) - MathF.Abs(oy);
            if (nz < 0f)
            {
                float oldOx = ox;
                ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
            }
            var n = new Vector3(ox, oy, nz);
            float len = n.Length();
            return len > 1e-6f ? n / len : Vector3.UnitY;
        }

        public static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
            {
                crc = Crc32Table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        /// <summary>
        /// Walks the top-down DAG groups and computes the prefix-resident group bitset consumed by the GPU
        /// <c>evalResidentDagCut</c> predicate. A group can refine iff all of its parents are reachable from
        /// root clusters via prefix-resident ancestor groups AND all of its child clusters reside in resident pages.
        /// </summary>
        public void ComputePrefixResidentGroups(ReadOnlySpan<bool> pageResident, Span<uint> outGroupResidentBitset)
        {
            if (pageResident.Length < _pages.Length)
            {
                throw new ArgumentException($"pageResident length ({pageResident.Length}) < PageCount ({_pages.Length}).", nameof(pageResident));
            }
            int requiredWords = GroupBitsetWordCount;
            if (outGroupResidentBitset.Length < requiredWords)
            {
                throw new ArgumentException($"outGroupResidentBitset length ({outGroupResidentBitset.Length}) < GroupBitsetWordCount ({requiredWords}).", nameof(outGroupResidentBitset));
            }

            outGroupResidentBitset.Clear();
            if (_groupsTopDown.Length == 0)
            {
                return;
            }

            bool[] clusterReachable = ArrayPool<bool>.Shared.Rent(_clusters.Length);
            try
            {
                Array.Clear(clusterReachable, 0, _clusters.Length);
                for (int i = 0; i < _clusters.Length; i++)
                {
                    if (_clusters[i].IsRoot && pageResident[_clusters[i].PageId])
                    {
                        clusterReachable[i] = true;
                    }
                }

                for (int gi = 0; gi < _groupsTopDown.Length; gi++)
                {
                    ref readonly var g = ref _groupsTopDown[gi];

                    bool allParentsReachable = true;
                    for (int pi = 0; pi < g.Parents.Length; pi++)
                    {
                        if (!clusterReachable[g.Parents[pi]])
                        {
                            allParentsReachable = false;
                            break;
                        }
                    }
                    if (!allParentsReachable)
                    {
                        continue;
                    }

                    bool allChildrenResident = true;
                    for (int ci = 0; ci < g.Children.Length; ci++)
                    {
                        if (!pageResident[_clusters[g.Children[ci]].PageId])
                        {
                            allChildrenResident = false;
                            break;
                        }
                    }
                    if (!allChildrenResident)
                    {
                        continue;
                    }

                    outGroupResidentBitset[gi >> 5] |= 1u << (gi & 31);
                    for (int ci = 0; ci < g.Children.Length; ci++)
                    {
                        clusterReachable[g.Children[ci]] = true;
                    }
                }
            }
            finally
            {
                ArrayPool<bool>.Shared.Return(clusterReachable);
            }
        }

        /// <summary>
        /// Expands a GPU feedback bitset of directly drawn pages (<paramref name="usedPageMask"/>)
        /// bottom-up across the DAG so every ancestor parent page and sibling child page required
        /// by <see cref="ComputePrefixResidentGroups"/> to keep those drawn clusters reachable is
        /// also marked used and protected from LRU self-eviction.
        /// </summary>
        public void ExpandUsedPagesWithAncestors(ReadOnlySpan<uint> usedPageMask, Span<uint> outExpandedPageMask)
        {
            int requiredWords = PageBitsetWordCount;
            if (outExpandedPageMask.Length < requiredWords)
            {
                throw new ArgumentException($"outExpandedPageMask length ({outExpandedPageMask.Length}) < PageBitsetWordCount ({requiredWords}).", nameof(outExpandedPageMask));
            }
            outExpandedPageMask.Clear();
            int copyWords = Math.Min(requiredWords, usedPageMask.Length);
            usedPageMask.Slice(0, copyWords).CopyTo(outExpandedPageMask);

            if (_groupsTopDown.Length == 0)
            {
                return;
            }

            for (int gi = _groupsTopDown.Length - 1; gi >= 0; gi--)
            {
                ref readonly var g = ref _groupsTopDown[gi];
                bool anyChildUsed = false;
                for (int ci = 0; ci < g.Children.Length; ci++)
                {
                    int cPid = _clusters[g.Children[ci]].PageId;
                    if (((outExpandedPageMask[cPid >> 5] >> (cPid & 31)) & 1u) != 0u)
                    {
                        anyChildUsed = true;
                        break;
                    }
                }
                if (!anyChildUsed)
                {
                    continue;
                }
                for (int ci = 0; ci < g.Children.Length; ci++)
                {
                    int cPid = _clusters[g.Children[ci]].PageId;
                    outExpandedPageMask[cPid >> 5] |= 1u << (cPid & 31);
                }
                for (int pi = 0; pi < g.Parents.Length; pi++)
                {
                    int pPid = _clusters[g.Parents[pi]].PageId;
                    outExpandedPageMask[pPid >> 5] |= 1u << (pPid & 31);
                }
            }
        }

        /// <summary>
        /// Expands a GPU-populated <paramref name="requestedGroupBitset"/> into the deduplicated list of
        /// non-resident child page IDs required to refine those groups.
        /// </summary>
        public void CollectMissingPagesForRequestedGroups(
            ReadOnlySpan<uint> requestedGroupBitset,
            ReadOnlySpan<bool> pageResident,
            List<ushort> outMissingPages)
        {
            if (outMissingPages is null) throw new ArgumentNullException(nameof(outMissingPages));
            if (pageResident.Length < _pages.Length)
            {
                throw new ArgumentException($"pageResident length ({pageResident.Length}) < PageCount ({_pages.Length}).", nameof(pageResident));
            }

            outMissingPages.Clear();
            if (_groupsTopDown.Length == 0 || requestedGroupBitset.Length == 0)
            {
                return;
            }

            bool[] missingMarked = ArrayPool<bool>.Shared.Rent(_pages.Length);
            try
            {
                Array.Clear(missingMarked, 0, _pages.Length);
                int wordCount = Math.Min(requestedGroupBitset.Length, GroupBitsetWordCount);
                for (int w = 0; w < wordCount; w++)
                {
                    uint bits = requestedGroupBitset[w];
                    while (bits != 0u)
                    {
                        int bit = BitOperations.TrailingZeroCount(bits);
                        bits &= bits - 1u;
                        int gi = (w << 5) | bit;
                        if (gi >= _groupsTopDown.Length)
                        {
                            break;
                        }

                        int[] children = _groupsTopDown[gi].Children;
                        for (int ci = 0; ci < children.Length; ci++)
                        {
                            ushort pid = _clusters[children[ci]].PageId;
                            if (!pageResident[pid] && !missingMarked[pid])
                            {
                                missingMarked[pid] = true;
                                outMissingPages.Add(pid);
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<bool>.Shared.Return(missingMarked);
            }
        }

        private static DagGroup[] BuildDagGroups(
            ClodCluster[] clusters,
            out uint[] clusterParentGroupIdx,
            out uint[] clusterOwnGroupIdx)
        {
            var childrenByKey = new Dictionary<DagGroupKey, List<int>>();
            var parentsByKey = new Dictionary<DagGroupKey, List<int>>();

            for (int i = 0; i < clusters.Length; i++)
            {
                ref readonly var c = ref clusters[i];
                if (!c.IsRoot && c.LodLevel < 255)
                {
                    var pKey = new DagGroupKey(c.MaterialId, (byte)(c.LodLevel + 1), c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError);
                    if (!childrenByKey.TryGetValue(pKey, out var list))
                    {
                        list = new List<int>(16);
                        childrenByKey[pKey] = list;
                    }
                    list.Add(i);
                }

                if (c.LodLevel > 0)
                {
                    var cKey = new DagGroupKey(c.MaterialId, c.LodLevel, c.SphereCenter, c.SphereRadius, c.Error);
                    if (!parentsByKey.TryGetValue(cKey, out var list))
                    {
                        list = new List<int>(8);
                        parentsByKey[cKey] = list;
                    }
                    list.Add(i);
                }
            }

            var groups = new List<DagGroup>(childrenByKey.Count);
            foreach (var kv in childrenByKey)
            {
                if (!parentsByKey.TryGetValue(kv.Key, out var parents) || parents.Count == 0)
                {
                    continue;
                }
                ref readonly var sampleParent = ref clusters[parents[0]];
                groups.Add(new DagGroup(
                    kv.Key.ParentLodLevel,
                    sampleParent.SphereCenter,
                    sampleParent.SphereRadius,
                    sampleParent.Error,
                    parents.ToArray(),
                    kv.Value.ToArray()));
            }

            // Process top-down: highest ParentLodLevel first, deterministic tie-break by first parent index
            groups.Sort(static (a, b) =>
            {
                int cmp = b.ParentLodLevel.CompareTo(a.ParentLodLevel);
                if (cmp != 0) return cmp;
                return a.Parents[0].CompareTo(b.Parents[0]);
            });

            var result = groups.ToArray();
            clusterParentGroupIdx = new uint[clusters.Length];
            clusterOwnGroupIdx = new uint[clusters.Length];
            Array.Fill(clusterParentGroupIdx, InvalidGroupIndex);
            Array.Fill(clusterOwnGroupIdx, InvalidGroupIndex);

            for (int gi = 0; gi < result.Length; gi++)
            {
                uint gu = (uint)gi;
                int[] parents = result[gi].Parents;
                for (int pi = 0; pi < parents.Length; pi++)
                {
                    clusterOwnGroupIdx[parents[pi]] = gu;
                }
                int[] children = result[gi].Children;
                for (int ci = 0; ci < children.Length; ci++)
                {
                    clusterParentGroupIdx[children[ci]] = gu;
                }
            }

            return result;
        }

        private static byte[] ReadAndVerifyPage(Stream src, in ClodPageDesc page, int pageId, string sourceName)
        {
            src.Position = (long)page.FileOffset;
            byte[] raw;

            if (page.IsCompressed)
            {
                byte[] comp = new byte[page.CompressedBytes];
                ReadExact(src, comp, sourceName);
                raw = new byte[page.UncompressedBytes];
                try
                {
                    using var ms = new MemoryStream(comp, writable: false);
                    using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                    ReadExact(zs, raw, sourceName);
                    if (zs.ReadByte() != -1)
                    {
                        throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} has trailing ZLib bytes.");
                    }
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' page {pageId} ZLib decompress failed: {ex.Message}", ex);
                }
            }
            else
            {
                raw = new byte[page.UncompressedBytes];
                ReadExact(src, raw, sourceName);
            }

            uint actualCrc = ComputeCrc32(raw);
            if (actualCrc != page.UncompressedCrc32)
            {
                throw new InvalidDataException(
                    $"CLOD '{sourceName}' page {pageId} CRC-32 mismatch (expected 0x{page.UncompressedCrc32:X8}, got 0x{actualCrc:X8}).");
            }

            return raw;
        }

        private static ClodPageBounds[] ComputePageBounds(int pageCount, ClodCluster[] clusters)
        {
            var bounds = new ClodPageBounds[pageCount];
            var minExt = new Vector3[pageCount];
            var maxExt = new Vector3[pageCount];
            var hasCluster = new bool[pageCount];
            var maxRadius = new float[pageCount];

            for (int i = 0; i < clusters.Length; i++)
            {
                ref readonly ClodCluster c = ref clusters[i];
                int pid = c.PageId;
                Vector3 rVec = new(c.SphereRadius);
                Vector3 cMin = c.SphereCenter - rVec;
                Vector3 cMax = c.SphereCenter + rVec;
                if (!hasCluster[pid])
                {
                    hasCluster[pid] = true;
                    minExt[pid] = cMin;
                    maxExt[pid] = cMax;
                }
                else
                {
                    minExt[pid] = Vector3.Min(minExt[pid], cMin);
                    maxExt[pid] = Vector3.Max(maxExt[pid], cMax);
                }
            }

            for (int p = 0; p < pageCount; p++)
            {
                if (hasCluster[p])
                {
                    bounds[p] = new ClodPageBounds((minExt[p] + maxExt[p]) * 0.5f, 0f);
                }
            }

            for (int i = 0; i < clusters.Length; i++)
            {
                ref readonly ClodCluster c = ref clusters[i];
                int pid = c.PageId;
                float r = Vector3.Distance(bounds[pid].SphereCenter, c.SphereCenter) + c.SphereRadius;
                if (r > maxRadius[pid])
                {
                    maxRadius[pid] = r;
                }
            }

            for (int p = 0; p < pageCount; p++)
            {
                if (hasCluster[p])
                {
                    bounds[p] = new ClodPageBounds(bounds[p].SphereCenter, maxRadius[p]);
                }
            }

            return bounds;
        }

        private static Vector3 ReadVec3(ReadOnlySpan<byte> s) =>
            new(
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(s.Slice(8, 4)));

        private static bool IsFiniteVec3(Vector3 v) =>
            float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static void ReadExact(Stream s, Span<byte> dst, string sourceName)
        {
            int total = 0;
            while (total < dst.Length)
            {
                int n = s.Read(dst.Slice(total));
                if (n <= 0)
                {
                    throw new InvalidDataException($"CLOD '{sourceName}' unexpected EOF at {total}/{dst.Length}.");
                }
                total += n;
            }
        }

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }
    }
}
