using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace RustToDust.Core
{
    public enum CgaZoneKind : byte
    {
        Plinth = 0,
        WallBay = 1,
        FloorSlab = 2,
        InteriorCore = 3,
        RoofSegment = 4,
    }

    public enum CgaMaterialClass : byte
    {
        FortressStone = 0,
        Concrete = 1,
        Masonry = 2,
        Steel = 3,
        TimberOrGlass = 4,
    }

    public enum CgaMicroZone : byte
    {
        OldTown = 0,
        Clavau = 1,
        Vissigen = 2,
        Ronquoz = 3,
        Suburban = 4,
        Fortress = 5,
        Civic = 6,
    }

    public enum CgaArchStyle : byte
    {
        Residential = 0,
        Industrial = 1,
        Fortress = 2,
    }

    [Flags]
    public enum CgaZoneFlags : byte
    {
        None = 0,
        GroundAnchored = 1 << 0,
        HasWindowOpenings = 1 << 1,
        Exterior = 1 << 2,
    }

    public readonly record struct CgaZoneMeta(
        ulong SupportMask,
        CgaZoneKind Kind,
        CgaMaterialClass MaterialClass,
        CgaZoneFlags Flags,
        byte ZoneIndex,
        float MaxHp,
        float MassKg,
        Vector3 BoundsMin,
        Vector3 BoundsMax)
    {
        public bool IsGroundAnchored => (Flags & CgaZoneFlags.GroundAnchored) != 0;
        public bool HasWindowOpenings => (Flags & CgaZoneFlags.HasWindowOpenings) != 0;
        public bool IsExterior => (Flags & CgaZoneFlags.Exterior) != 0;
    }

    public readonly record struct CgaBuildingMeta(
        ushort BuildingId,
        byte Tx,
        byte Tz,
        byte LocalSlot,
        CgaMicroZone MicroZone,
        CgaArchStyle ArchStyle,
        byte ZoneCount,
        int FirstZoneIndex,
        uint Egid,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        float GroundY,
        float RoofY,
        ulong GroundAnchoredMask,
        string Name);

    public readonly record struct RcgaPackedVertex(
        short Qx,
        short Qy,
        short Qz,
        sbyte OctNx,
        sbyte OctNy,
        ushort Qu,
        ushort Qv,
        byte ZoneIndex,
        byte MaterialPaletteId,
        byte EdgeWearAo,
        byte BldgLocalSlot);

    public readonly record struct RcgaDecodedVertex(
        Vector3 Position,
        Vector3 Normal,
        Vector2 Uv,
        byte ZoneIndex,
        byte MaterialPaletteId,
        byte EdgeWearAo,
        byte BldgLocalSlot);

    public readonly record struct RcgaBuildingHeader(
        ushort BuildingId,
        byte ZoneCount,
        byte LocalSlot,
        Vector3 PosOrigin,
        Vector3 PosScale,
        int FirstZoneSliceIndex);

    public readonly record struct RcgaZoneSlice(
        int RenderVertOffset,
        int RenderVertCount,
        int RenderIndexOffset,
        int RenderIndexCount,
        int ColVertOffset,
        int ColVertCount,
        int ColIndexOffset,
        int ColIndexCount);

    public sealed class RcgaTileGeometry
    {
        internal RcgaTileGeometry(
            int tx,
            int tz,
            RcgaBuildingHeader[] buildings,
            RcgaZoneSlice[] slices,
            RcgaPackedVertex[] vertices,
            ushort[] indices)
        {
            Tx = tx;
            Tz = tz;
            Buildings = buildings;
            Slices = slices;
            Vertices = vertices;
            Indices = indices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public RcgaBuildingHeader[] Buildings { get; }
        public RcgaZoneSlice[] Slices { get; }
        public RcgaPackedVertex[] Vertices { get; }
        public ushort[] Indices { get; }

        public Vector3 DecodePosition(in RcgaBuildingHeader bldg, in RcgaPackedVertex v) =>
            new(
                bldg.PosOrigin.X + v.Qx * bldg.PosScale.X,
                bldg.PosOrigin.Y + v.Qy * bldg.PosScale.Y,
                bldg.PosOrigin.Z + v.Qz * bldg.PosScale.Z);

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

        public RcgaDecodedVertex DecodeVertex(in RcgaBuildingHeader bldg, in RcgaPackedVertex v) =>
            new(
                Position: DecodePosition(in bldg, in v),
                Normal: DecodeOctNormal(v.OctNx, v.OctNy),
                Uv: new Vector2(v.Qu * SionCityCatalog.UvScale, v.Qv * SionCityCatalog.UvScale),
                ZoneIndex: v.ZoneIndex,
                MaterialPaletteId: v.MaterialPaletteId,
                EdgeWearAo: v.EdgeWearAo,
                BldgLocalSlot: v.BldgLocalSlot);
    }

    public sealed class SionCityCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float UvScale = 1f / 1024f;

        private readonly string _sionDirectory;
        private readonly CgaBuildingMeta[] _buildings;
        private readonly CgaZoneMeta[] _zones;
        private readonly int[][] _tileBuildingIndices;
        private readonly object _tileLock = new();
        private readonly RcgaTileGeometry?[] _tileCache = new RcgaTileGeometry?[TileCount];

        private SionCityCatalog(
            string sionDirectory,
            string assetFingerprint,
            CgaBuildingMeta[] buildings,
            CgaZoneMeta[] zones,
            int[][] tileBuildingIndices)
        {
            _sionDirectory = sionDirectory;
            AssetFingerprint = assetFingerprint;
            _buildings = buildings;
            _zones = zones;
            _tileBuildingIndices = tileBuildingIndices;
        }

        public string AssetFingerprint { get; }
        public IReadOnlyList<CgaBuildingMeta> Buildings => _buildings;
        public IReadOnlyList<CgaZoneMeta> Zones => _zones;

        public ReadOnlySpan<CgaZoneMeta> GetZonesForBuilding(ushort buildingId)
        {
            ref readonly var b = ref _buildings[buildingId];
            return _zones.AsSpan(b.FirstZoneIndex, b.ZoneCount);
        }

        public IReadOnlyList<int> GetBuildingIdsForTile(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return Array.Empty<int>();
            }
            return _tileBuildingIndices[tz * TileGrid + tx];
        }

        public static SionCityCatalog Load(string sionDirectory)
        {
            string cgaPath = Path.Combine(sionDirectory, "buildings_cga.bin");
            byte[] raw = File.ReadAllBytes(cgaPath);
            if (raw.Length < 64)
            {
                throw new InvalidDataException($"buildings_cga.bin '{cgaPath}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, 64);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'C' || hdr[2] != (byte)'G' || hdr[3] != (byte)'B')
            {
                throw new InvalidDataException($"Invalid RCGB magic in '{cgaPath}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RCGB version {version} in '{cgaPath}'.");
            }

            int bldgCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)));
            int totalZoneCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4)));
            uint tileGrid = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            if (tileGrid != TileGrid)
            {
                throw new InvalidDataException($"Unexpected RCGB tileGrid {tileGrid} != {TileGrid} in '{cgaPath}'.");
            }

            string fingerprint = "rcga:" + Convert.ToHexString(hdr.Slice(24, 32)).ToLowerInvariant();
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(56, 4));
            int uncompLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(60, 4)));

            byte[] body;
            if ((flags & 1u) != 0)
            {
                body = new byte[uncompLen];
                using var ms = new MemoryStream(raw, 64, raw.Length - 64, writable: false);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                ReadExact(z, body, cgaPath);
            }
            else
            {
                body = raw.AsSpan(64).ToArray();
            }

            int expectedMin = bldgCount * 64 + totalZoneCount * 44 + 4;
            if (body.Length < expectedMin)
            {
                throw new InvalidDataException($"RCGB body truncated in '{cgaPath}': {body.Length} < {expectedMin}.");
            }

            ReadOnlySpan<byte> bSpan = body;
            int zBase = bldgCount * 64;
            int strTableOffset = zBase + totalZoneCount * 44;
            int strBytesLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(strTableOffset, 4)));
            ReadOnlySpan<byte> strBytes = bSpan.Slice(strTableOffset + 4, strBytesLen);

            var buildings = new CgaBuildingMeta[bldgCount];
            var tileLists = new List<int>[TileCount];
            for (int i = 0; i < TileCount; i++)
            {
                tileLists[i] = new List<int>(4);
            }

            for (int i = 0; i < bldgCount; i++)
            {
                int off = i * 64;
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(off, 2));
                byte tx = bSpan[off + 2];
                byte tz = bSpan[off + 3];
                byte localSlot = bSpan[off + 4];
                var microZone = (CgaMicroZone)bSpan[off + 5];
                var archStyle = (CgaArchStyle)bSpan[off + 6];
                byte zoneCount = bSpan[off + 7];
                int firstZone = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 8, 4)));
                uint egid = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 12, 4));
                var bmin = ReadVec3(bSpan.Slice(off + 16, 12));
                var bmax = ReadVec3(bSpan.Slice(off + 28, 12));
                float groundY = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 40, 4));
                float roofY = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 44, 4));
                ulong groundAnchoredMask = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(off + 48, 8));
                uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 56, 4));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(off + 60, 2));

                string name = "";
                if (nameOff != 0xFFFFFFFFu && nameLen > 0 && nameOff + nameLen <= (uint)strBytes.Length)
                {
                    name = Encoding.UTF8.GetString(strBytes.Slice((int)nameOff, nameLen));
                }

                buildings[i] = new CgaBuildingMeta(
                    bid, tx, tz, localSlot, microZone, archStyle, zoneCount, firstZone, egid,
                    bmin, bmax, groundY, roofY, groundAnchoredMask, name);

                if (tx < TileGrid && tz < TileGrid)
                {
                    tileLists[tz * TileGrid + tx].Add(bid);
                }
            }

            var zones = new CgaZoneMeta[totalZoneCount];
            for (int z = 0; z < totalZoneCount; z++)
            {
                int off = zBase + z * 44;
                ulong supportMask = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(off, 8));
                var kind = (CgaZoneKind)bSpan[off + 8];
                var matClass = (CgaMaterialClass)bSpan[off + 9];
                var zFlags = (CgaZoneFlags)bSpan[off + 10];
                byte zIdx = bSpan[off + 11];
                float maxHp = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 12, 4));
                float massKg = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 16, 4));
                var zMin = ReadVec3(bSpan.Slice(off + 20, 12));
                var zMax = ReadVec3(bSpan.Slice(off + 32, 12));
                zones[z] = new CgaZoneMeta(supportMask, kind, matClass, zFlags, zIdx, maxHp, massKg, zMin, zMax);
            }

            var tileArrays = new int[TileCount][];
            for (int i = 0; i < TileCount; i++)
            {
                tileArrays[i] = tileLists[i].Count == 0 ? Array.Empty<int>() : tileLists[i].ToArray();
            }

            return new SionCityCatalog(sionDirectory, fingerprint, buildings, zones, tileArrays);
        }

        public bool TryGetTileGeometry(int tx, int tz, out RcgaTileGeometry? tile)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                tile = null;
                return false;
            }

            int idx = tz * TileGrid + tx;
            if (_tileBuildingIndices[idx].Length == 0)
            {
                tile = null;
                return false;
            }

            lock (_tileLock)
            {
                tile = _tileCache[idx];
                if (tile is not null)
                {
                    return true;
                }
            }

            string path = Path.Combine(_sionDirectory, "tiles", $"city_{tx}_{tz}.rcga");
            if (!File.Exists(path))
            {
                tile = null;
                return false;
            }

            var loaded = LoadRcgaTile(path, tx, tz);
            lock (_tileLock)
            {
                _tileCache[idx] ??= loaded;
                tile = _tileCache[idx];
            }
            return tile is not null;
        }

        public void BuildTileCollisionMesh(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();

            if (!TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return;
            }

            var bldgs = tile.Buildings;
            var slices = tile.Slices;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            for (int b = 0; b < bldgs.Length; b++)
            {
                ref readonly var bh = ref bldgs[b];
                ulong collapsed = getCollapsedMask is not null ? getCollapsedMask(bh.BuildingId) : 0UL;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) != 0)
                    {
                        continue;
                    }

                    ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];
                    int baseVertex = outVerts.Count;
                    for (int vi = 0; vi < sl.ColVertCount; vi++)
                    {
                        outVerts.Add(tile.DecodePosition(in bh, in verts[sl.ColVertOffset + vi]));
                    }
                    for (int ii = 0; ii < sl.ColIndexCount; ii++)
                    {
                        outIndices.Add(baseVertex + indices[sl.ColIndexOffset + ii]);
                    }
                }
            }
        }

        /// <summary>
        /// Flood-check over SupportMask DAG: returns updated collapsed mask including any
        /// above-ground zones that can no longer transitively reach an IsGroundAnchored zone.
        /// </summary>
        public ulong ComputeUnsupportedCollapsedMask(ushort buildingId, ulong collapsedMask)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            if (n == 0)
            {
                return collapsedMask;
            }

            var zones = _zones.AsSpan(b.FirstZoneIndex, n);
            ulong alive = (~collapsedMask) & (n == 64 ? ulong.MaxValue : ((1UL << n) - 1UL));
            ulong supported = alive & b.GroundAnchoredMask;

            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < n; i++)
                {
                    ulong bit = 1UL << i;
                    if ((alive & bit) == 0 || (supported & bit) != 0)
                    {
                        continue;
                    }
                    if ((zones[i].SupportMask & supported) != 0)
                    {
                        supported |= bit;
                        changed = true;
                    }
                }
            }

            ulong allMask = n == 64 ? ulong.MaxValue : ((1UL << n) - 1UL);
            return collapsedMask | (allMask & ~supported);
        }

        public bool ValidateSupportDag(ushort buildingId, out bool hasCycle, out bool allReachGround)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            var zones = _zones.AsSpan(b.FirstZoneIndex, n);
            Span<byte> color = stackalloc byte[n];
            hasCycle = false;

            for (int i = 0; i < n; i++)
            {
                if (color[i] == 0)
                {
                    DfsCycle(i, zones, color, ref hasCycle);
                }
            }

            ulong collapsedAfterFlood = ComputeUnsupportedCollapsedMask(buildingId, 0UL);
            allReachGround = collapsedAfterFlood == 0UL;
            return !hasCycle && allReachGround;

            static void DfsCycle(int u, ReadOnlySpan<CgaZoneMeta> zs, Span<byte> c, ref bool cycle)
            {
                c[u] = 1;
                ulong sm = zs[u].SupportMask;
                for (int v = 0; v < zs.Length; v++)
                {
                    if (((sm >> v) & 1UL) != 0)
                    {
                        if (c[v] == 1)
                        {
                            cycle = true;
                        }
                        else if (c[v] == 0)
                        {
                            DfsCycle(v, zs, c, ref cycle);
                        }
                    }
                }
                c[u] = 2;
            }
        }

        public static RcgaTileGeometry LoadRcgaTile(string path, int expectedTx = -1, int expectedTz = -1)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < 24)
            {
                throw new InvalidDataException($"RCGA file '{path}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, 24);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'C' || hdr[2] != (byte)'G' || hdr[3] != (byte)'A')
            {
                throw new InvalidDataException($"Invalid RCGA magic in '{path}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RCGA version {version} in '{path}'.");
            }

            int tx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
            int tz = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
            if ((expectedTx >= 0 && tx != expectedTx) || (expectedTz >= 0 && tz != expectedTz))
            {
                throw new InvalidDataException($"RCGA tile mismatch in '{path}': ({tx},{tz}) != ({expectedTx},{expectedTz}).");
            }

            int bldgCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4)));
            int uncompBytes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4)));

            byte[] payload = new byte[uncompBytes];
            using (var ms = new MemoryStream(raw, 24, raw.Length - 24, writable: false))
            using (var z = new ZLibStream(ms, CompressionMode.Decompress))
            {
                ReadExact(z, payload, path);
            }

            ReadOnlySpan<byte> p = payload;
            int off = 0;
            var bldgs = new RcgaBuildingHeader[bldgCount];
            int totalSlices = 0;
            for (int i = 0; i < bldgCount; i++)
            {
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                byte zCnt = p[off + 2];
                byte localSlot = p[off + 3];
                var origin = ReadVec3(p.Slice(off + 4, 12));
                var scale = ReadVec3(p.Slice(off + 16, 12));
                int firstSlice = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 28, 4)));
                bldgs[i] = new RcgaBuildingHeader(bid, zCnt, localSlot, origin, scale, firstSlice);
                totalSlices += zCnt;
                off += 36;
            }

            var slices = new RcgaZoneSlice[totalSlices];
            int totalVerts = 0;
            int totalIndices = 0;
            for (int s = 0; s < totalSlices; s++)
            {
                int rvCnt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4)));
                int riCnt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 4, 4)));
                int cvCnt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 8, 4)));
                int ciCnt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 12, 4)));
                off += 16;

                int rVertOff = totalVerts;
                totalVerts += rvCnt;
                int rIdxOff = totalIndices;
                totalIndices += riCnt;

                int cVertOff = totalVerts;
                totalVerts += cvCnt;
                int cIdxOff = totalIndices;
                totalIndices += ciCnt;

                slices[s] = new RcgaZoneSlice(rVertOff, rvCnt, rIdxOff, riCnt, cVertOff, cvCnt, cIdxOff, ciCnt);
            }

            var allVerts = new RcgaPackedVertex[totalVerts];
            var allIndices = new ushort[totalIndices];
            for (int s = 0; s < totalSlices; s++)
            {
                ref readonly var sl = ref slices[s];
                ReadVertices(p, ref off, allVerts.AsSpan(sl.RenderVertOffset, sl.RenderVertCount));
                ReadIndices(p, ref off, allIndices.AsSpan(sl.RenderIndexOffset, sl.RenderIndexCount));
                ReadVertices(p, ref off, allVerts.AsSpan(sl.ColVertOffset, sl.ColVertCount));
                ReadIndices(p, ref off, allIndices.AsSpan(sl.ColIndexOffset, sl.ColIndexCount));
            }

            if (off != payload.Length)
            {
                throw new InvalidDataException($"RCGA payload byte mismatch in '{path}': parsed {off} != {payload.Length}.");
            }

            return new RcgaTileGeometry(tx, tz, bldgs, slices, allVerts, allIndices);
        }

        private static void ReadVertices(ReadOnlySpan<byte> src, ref int off, Span<RcgaPackedVertex> dst)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off + 4, 2));
                sbyte nx = unchecked((sbyte)src[off + 6]);
                sbyte ny = unchecked((sbyte)src[off + 7]);
                ushort qu = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 8, 2));
                ushort qv = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 10, 2));
                byte c0 = src[off + 12];
                byte c1 = src[off + 13];
                byte c2 = src[off + 14];
                byte c3 = src[off + 15];
                dst[i] = new RcgaPackedVertex(qx, qy, qz, nx, ny, qu, qv, c0, c1, c2, c3);
                off += 16;
            }
        }

        private static void ReadIndices(ReadOnlySpan<byte> src, ref int off, Span<ushort> dst)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                dst[i] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2));
                off += 2;
            }
        }

        private static Vector3 ReadVec3(ReadOnlySpan<byte> src) =>
            new(
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(8, 4)));

        private static void ReadExact(Stream s, byte[] dst, string path)
        {
            int total = 0;
            while (total < dst.Length)
            {
                int read = s.Read(dst, total, dst.Length - total);
                if (read <= 0)
                {
                    throw new InvalidDataException($"Unexpected EOF decompressing '{path}' at {total}/{dst.Length}.");
                }
                total += read;
            }
        }
    }
}
