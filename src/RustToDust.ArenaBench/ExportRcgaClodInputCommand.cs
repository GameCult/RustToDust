using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using RustToDust.Core;

namespace RustToDust.ArenaBench
{
    public static class ExportRcgaClodInputCommand
    {
        public const uint MagicRce1 = 0x31454352u; // "RCE1" little-endian
        public const uint MagicRce2 = 0x32454352u; // "RCE2" little-endian
        public const int VertexStrideBytes = 44;
        public const int VertexStrideBytesV2 = 48;
        public const int MaxSimplifiedBayQuads = 6; // <= 12 tris/bay
        public const float MinFrontLayerGapM = 0.020f; // >= 20 mm monotonic +Z separation (>= 14.5 mm >= 12 mm even after <= 5.49 mm diagonal quantization)

        private readonly record struct ExportVertex(
            Vector3 Pos,
            Vector3 Normal,
            Vector2 Uv,
            byte ZoneIndex,
            byte PalRaw,
            byte EdgeWearAo,
            byte LocalSlot,
            uint BuildingId,
            ushort PackedRoofRgb555,
            ushort Reserved = 0,
            byte TileIdx = 0);

        private readonly record struct SimplifiedKitVertex(
            Vector3 Pos,
            Vector3 Normal,
            Vector2 Uv,
            byte KitSlot,
            byte EdgeAo);

        private sealed class SimplifiedKitMesh
        {
            public static readonly SimplifiedKitMesh Empty = new(Array.Empty<SimplifiedKitVertex>(), Array.Empty<int>());

            public SimplifiedKitMesh(SimplifiedKitVertex[] vertices, int[] cwIndices)
            {
                Vertices = vertices;
                CwIndices = cwIndices;
            }

            public SimplifiedKitVertex[] Vertices { get; }
            public int[] CwIndices { get; }
            public bool IsEmpty => Vertices.Length == 0 || CwIndices.Length == 0;
        }

        private struct ProxyQuadCand
        {
            public byte KitSlot;
            public byte Axis; // 0:+Z, 1:-Z, 2:+X, 3:-X, 4:+Y, 5:-Y
            public float UMin, UMax;
            public float VMin, VMax;
            public float WMin, WMax;
            public double Area;
            public double AoWeighted;
            public float Score;
        }

        private readonly record struct PlacedFrontQuad(
            float UMin,
            float UMax,
            float VMin,
            float VMax,
            float W,
            byte Slot);

        public static int Run(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench export-rcga-clod-input --map-dir <dir> --out <path.rcgaexp> [--format <v2|v3>] [--kits-root <dir>]");
                return 0;
            }

            string? mapDir = null;
            string? outPath = null;
            string format = "v2";
            string? kitsRoot = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--map-dir":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: Missing value after '--map-dir'.");
                            return 1;
                        }
                        mapDir = args[++i];
                        break;
                    case "--out":
                    case "-o":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine($"Error: Missing value after '{args[i]}'.");
                            return 1;
                        }
                        outPath = args[++i];
                        break;
                    case "--format":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: Missing value after '--format'.");
                            return 1;
                        }
                        format = args[++i].Trim().ToLowerInvariant();
                        break;
                    case "--kits-root":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: Missing value after '--kits-root'.");
                            return 1;
                        }
                        kitsRoot = args[++i];
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown export-rcga-clod-input argument '{args[i]}'.");
                        return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(mapDir))
            {
                Console.Error.WriteLine("Error: --map-dir <dir> is required.");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("Error: --out <path.rcgaexp> is required.");
                return 1;
            }
            if (format is not ("v2" or "v3"))
            {
                Console.Error.WriteLine($"Error: Unsupported --format '{format}' (expected 'v2' or 'v3').");
                return 1;
            }

            try
            {
                if (format == "v3")
                {
                    ExportV3(mapDir, outPath, kitsRoot);
                }
                else
                {
                    Export(mapDir, outPath);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"export-rcga-clod-input failed: {ex.Message}");
                return 1;
            }
        }

        public static void Export(string mapDir, string outPath)
        {
            var catalog = SionCityCatalog.Load(mapDir);
            IReadOnlySet<int>? replacedBids = TryResolveReplacedLandmarkBids(mapDir, null, out var resolved)
                ? resolved
                : null;

            var outVerts = new List<ExportVertex>(1 << 20);
            var outIndices = new List<uint>(1 << 21);
            uint maxBuildingId = 0;
            int nonEmptyTiles = 0;
            int skippedDegenerateTris = 0;

            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    var staged = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz, replacedBids);
                    if (staged.IsEmpty)
                    {
                        continue;
                    }
                    if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null)
                    {
                        continue;
                    }

                    var unpacked = tile.GetOrBuildUnpackedRenderTile();
                    int vertCount = staged.Positions.Length;

                    var vertBuildingId = new uint[vertCount];
                    var vertPackedRoof = new ushort[vertCount];
                    var bldgs = catalog.Buildings;

                    for (int b = 0; b < tile.Buildings.Length; b++)
                    {
                        ref readonly var bh = ref tile.Buildings[b];
                        uint bid = bh.BuildingId;
                        ushort packedRoof = bh.BuildingId < bldgs.Count
                            ? bldgs[bh.BuildingId].PackedRoofRgb555
                            : (ushort)0;
                        int vOff = unpacked.BldgVertOffsets[b];
                        int vCnt = unpacked.BldgVertCounts[b];
                        Array.Fill(vertBuildingId, bid, vOff, vCnt);
                        Array.Fill(vertPackedRoof, packedRoof, vOff, vCnt);
                    }

                    var localRemap = new int[vertCount];
                    Array.Fill(localRemap, -1);

                    int[] indices = staged.BaseIndices;
                    var positions = staged.Positions;
                    var normals = staged.Normals;
                    var uvs = staged.Uvs;
                    var colors = staged.ColorsRgba;

                    bool tileHadTris = false;

                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        int a = indices[i];
                        int b = indices[i + 1];
                        int c = indices[i + 2];
                        if (a == b || b == c || c == a)
                        {
                            skippedDegenerateTris++;
                            continue;
                        }

                        uint ga = MapVertex(a);
                        uint gb = MapVertex(b);
                        uint gc = MapVertex(c);

                        outIndices.Add(ga);
                        outIndices.Add(gb);
                        outIndices.Add(gc);
                        tileHadTris = true;
                    }

                    if (tileHadTris)
                    {
                        nonEmptyTiles++;
                    }

                    uint MapVertex(int vi)
                    {
                        int mapped = localRemap[vi];
                        if (mapped >= 0)
                        {
                            return (uint)mapped;
                        }

                        int newIdx = outVerts.Count;
                        localRemap[vi] = newIdx;

                        Vector4 col = colors[vi];
                        byte zoneIndex = (byte)Math.Clamp((int)MathF.Round(col.X * 255f), 0, 255);
                        byte palRaw = (byte)Math.Clamp((int)MathF.Round(col.Y * 255f), 0, 255);
                        byte edgeWearAo = (byte)Math.Clamp((int)MathF.Round(col.Z * 255f), 0, 255);
                        byte localSlot = (byte)Math.Clamp((int)MathF.Round(col.W * 255f), 0, 255);
                        uint bid = vertBuildingId[vi];
                        if (bid > maxBuildingId)
                        {
                            maxBuildingId = bid;
                        }

                        outVerts.Add(new ExportVertex(
                            positions[vi],
                            normals[vi],
                            uvs[vi],
                            zoneIndex,
                            palRaw,
                            edgeWearAo,
                            localSlot,
                            bid,
                            vertPackedRoof[vi]));

                        return (uint)newIdx;
                    }
                }
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 16);
            Span<byte> hdr = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), MagicRce1);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)outVerts.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(8, 4), (uint)outIndices.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), maxBuildingId);
            fs.Write(hdr);

            byte[] vertBuf = new byte[4096 * VertexStrideBytes];
            int vCursor = 0;
            while (vCursor < outVerts.Count)
            {
                int batch = Math.Min(4096, outVerts.Count - vCursor);
                for (int i = 0; i < batch; i++)
                {
                    ExportVertex v = outVerts[vCursor + i];
                    Span<byte> dst = vertBuf.AsSpan(i * VertexStrideBytes, VertexStrideBytes);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(0, 4), v.Pos.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(4, 4), v.Pos.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(8, 4), v.Pos.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(12, 4), v.Normal.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(16, 4), v.Normal.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(20, 4), v.Normal.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(24, 4), v.Uv.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(28, 4), v.Uv.Y);
                    dst[32] = v.ZoneIndex;
                    dst[33] = v.PalRaw;
                    dst[34] = v.EdgeWearAo;
                    dst[35] = v.LocalSlot;
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(36, 4), v.BuildingId);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(40, 2), v.PackedRoofRgb555);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(42, 2), 0);
                }
                fs.Write(vertBuf, 0, batch * VertexStrideBytes);
                vCursor += batch;
            }

            byte[] idxBuf = new byte[16384 * 4];
            int iCursor = 0;
            while (iCursor < outIndices.Count)
            {
                int batch = Math.Min(16384, outIndices.Count - iCursor);
                for (int i = 0; i < batch; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(idxBuf.AsSpan(i * 4, 4), outIndices[iCursor + i]);
                }
                fs.Write(idxBuf, 0, batch * 4);
                iCursor += batch;
            }

            Console.WriteLine(
                $"export-rcga-clod-input OK -> {outPath}\n" +
                $"  tiles: {nonEmptyTiles} non-empty, verts: {outVerts.Count:N0}, tris: {outIndices.Count / 3:N0} (skipped {skippedDegenerateTris:N0} masked/degenerate), maxBuildingId={maxBuildingId}");
        }

        public static void ExportV3(string mapDir, string outPath, string? kitsRoot = null)
        {
            string resolvedKitsRoot = ResolveKitsRoot(mapDir, kitsRoot);
            var replacedBids = ResolveReplacedLandmarkBids(mapDir, resolvedKitsRoot);
            var catalog = SionCityCatalog.Load(mapDir);
            var bldgs = catalog.Buildings;

            var outVerts = new List<ExportVertex>(1 << 22);
            var outIndices = new List<uint>(1 << 23);
            uint maxBuildingId = 0;
            int nonEmptyTiles = 0;
            int skippedDegenerateTris = 0;

            // 1. Emit all RCGA geometry with reserved = 0 (isKit = false) and per-tile tileIdx = (tz << 4) | tx
            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    var staged = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz, replacedBids);
                    if (staged.IsEmpty)
                    {
                        continue;
                    }
                    if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null)
                    {
                        continue;
                    }

                    byte defaultTileIdx = (byte)((tz << 4) | tx);
                    var unpacked = tile.GetOrBuildUnpackedRenderTile();
                    int vertCount = staged.Positions.Length;

                    var vertBuildingId = new uint[vertCount];
                    var vertPackedRoof = new ushort[vertCount];
                    var vertTileIdx = new byte[vertCount];
                    Array.Fill(vertTileIdx, defaultTileIdx);

                    for (int b = 0; b < tile.Buildings.Length; b++)
                    {
                        ref readonly var bh = ref tile.Buildings[b];
                        uint bid = bh.BuildingId;
                        ushort packedRoof = bid < bldgs.Count
                            ? bldgs[(int)bid].PackedRoofRgb555
                            : (ushort)0;
                        byte bTileIdx = bid < bldgs.Count
                            ? (byte)((bldgs[(int)bid].Tz << 4) | bldgs[(int)bid].Tx)
                            : defaultTileIdx;
                        int vOff = unpacked.BldgVertOffsets[b];
                        int vCnt = unpacked.BldgVertCounts[b];
                        Array.Fill(vertBuildingId, bid, vOff, vCnt);
                        Array.Fill(vertPackedRoof, packedRoof, vOff, vCnt);
                        Array.Fill(vertTileIdx, bTileIdx, vOff, vCnt);
                    }

                    var localRemap = new int[vertCount];
                    Array.Fill(localRemap, -1);

                    int[] indices = staged.BaseIndices;
                    var positions = staged.Positions;
                    var normals = staged.Normals;
                    var uvs = staged.Uvs;
                    var colors = staged.ColorsRgba;

                    bool tileHadTris = false;

                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        int a = indices[i];
                        int b = indices[i + 1];
                        int c = indices[i + 2];
                        if (a == b || b == c || c == a)
                        {
                            skippedDegenerateTris++;
                            continue;
                        }

                        uint ga = MapRcgaVertex(a);
                        uint gb = MapRcgaVertex(b);
                        uint gc = MapRcgaVertex(c);

                        outIndices.Add(ga);
                        outIndices.Add(gb);
                        outIndices.Add(gc);
                        tileHadTris = true;
                    }

                    if (tileHadTris)
                    {
                        nonEmptyTiles++;
                    }

                    uint MapRcgaVertex(int vi)
                    {
                        int mapped = localRemap[vi];
                        if (mapped >= 0)
                        {
                            return (uint)mapped;
                        }

                        int newIdx = outVerts.Count;
                        localRemap[vi] = newIdx;

                        Vector4 col = colors[vi];
                        byte zoneIndex = (byte)Math.Clamp((int)MathF.Round(col.X * 255f), 0, 255);
                        byte palRaw = (byte)Math.Clamp((int)MathF.Round(col.Y * 255f), 0, 255);
                        byte edgeWearAo = (byte)Math.Clamp((int)MathF.Round(col.Z * 255f), 0, 255);
                        byte localSlot = (byte)Math.Clamp((int)MathF.Round(col.W * 255f), 0, 255);
                        uint bid = vertBuildingId[vi];
                        if (bid > maxBuildingId)
                        {
                            maxBuildingId = bid;
                        }

                        outVerts.Add(new ExportVertex(
                            positions[vi],
                            normals[vi],
                            uvs[vi],
                            zoneIndex,
                            palRaw,
                            edgeWearAo,
                            localSlot,
                            bid,
                            vertPackedRoof[vi],
                            Reserved: 0,
                            TileIdx: vertTileIdx[vi]));

                        return (uint)newIdx;
                    }
                }
            }

            int rcgaVertCount = outVerts.Count;
            int rcgaTriCount = outIndices.Count / 3;

            // 2. Append simplified <= 12-tri/bay 3D facade shells from SionTileMeshStaging.BuildCityKitBatch
            var kitBatch = SionTileMeshStaging.BuildCityKitBatch(catalog, replacedBids);
            var proxyCache = new Dictionary<(string RelPath, bool IsFlatWall), SimplifiedKitMesh>(64);
            int placedBays = 0;
            int missingGlbs = 0;

            for (int bi = 0; bi < kitBatch.Bays.Length; bi++)
            {
                ref readonly var bay = ref kitBatch.Bays[bi];
                if (replacedBids.Contains(bay.BuildingId))
                {
                    continue;
                }
                if (bay.BuildingId >= bldgs.Count)
                {
                    continue;
                }

                bool isFlatWall = (bay.Flags & SionTileMeshStaging.CityKitFlagFlatWallRole) != 0;
                var cacheKey = (bay.RelativeGlbPath, isFlatWall);
                if (!proxyCache.TryGetValue(cacheKey, out var proxy))
                {
                    string glbFullPath = ResolveKitGlbPath(resolvedKitsRoot, bay.RelativeGlbPath);
                    if (!File.Exists(glbFullPath))
                    {
                        missingGlbs++;
                        proxy = SimplifiedKitMesh.Empty;
                    }
                    else
                    {
                        var decoded = SionKitGlbDecoder.DecodeFile(glbFullPath);
                        proxy = BuildSimplifiedKitProxy(decoded, isFlatWall);
                    }
                    proxyCache[cacheKey] = proxy;
                }

                if (proxy.IsEmpty)
                {
                    continue;
                }

                var bm = bldgs[bay.BuildingId];
                byte tileIdx = (byte)((bm.Tz << 4) | bm.Tx);
                if (bay.BuildingId > maxBuildingId)
                {
                    maxBuildingId = bay.BuildingId;
                }

                ConstructiveKitCatalog.UnpackPaletteColorG(
                    bay.CustomData.Y,
                    out int wallPalInt,
                    out bool isCivic,
                    out ConstructiveFacadeStyle facadeStyle);
                int shutterAwningRaw = Math.Clamp((int)MathF.Round(bay.CustomData.Z * 255f), 0, 255);
                byte shutterPal = (byte)(shutterAwningRaw & 31);
                byte awningChoice = (byte)((shutterAwningRaw >> 5) & 7);
                byte wallPal = (byte)Math.Clamp(wallPalInt, 0, 31);

                float cy = MathF.Cos(bay.YawRad);
                float sy = MathF.Sin(bay.YawRad);
                float sx = MathF.Max(bay.ScaleX, 1e-4f);
                float syScale = MathF.Max(bay.ScaleY, 1e-4f);
                float invSx = 1f / sx;
                float invSy = 1f / syScale;

                uint baseVert = (uint)outVerts.Count;
                var pVerts = proxy.Vertices;
                for (int vi = 0; vi < pVerts.Length; vi++)
                {
                    ref readonly var pv = ref pVerts[vi];
                    float lx = pv.Pos.X * sx;
                    float ly = pv.Pos.Y * syScale;
                    float lz = pv.Pos.Z;
                    var worldPos = new Vector3(
                        bay.Position.X + cy * lx + sy * lz,
                        bay.Position.Y + ly,
                        bay.Position.Z - sy * lx + cy * lz);

                    float lnx = pv.Normal.X * invSx;
                    float lny = pv.Normal.Y * invSy;
                    float lnz = pv.Normal.Z;
                    var worldNorm = new Vector3(
                        cy * lnx + sy * lnz,
                        lny,
                        -sy * lnx + cy * lnz);
                    float nLenSq = worldNorm.LengthSquared();
                    worldNorm = nLenSq > 1e-12f ? worldNorm / MathF.Sqrt(nLenSq) : Vector3.UnitZ;

                    ClodKitVertexAttrs.Pack(
                        isKit: true,
                        kitSlot: pv.KitSlot,
                        isCivic: isCivic,
                        facadeStyle: facadeStyle,
                        wallPal: wallPal,
                        shutterPal: shutterPal,
                        awningChoice: awningChoice,
                        out byte palRaw,
                        out ushort reserved);

                    outVerts.Add(new ExportVertex(
                        worldPos,
                        worldNorm,
                        pv.Uv,
                        bay.ZoneIndex,
                        palRaw,
                        pv.EdgeAo,
                        bay.LocalSlot,
                        bay.BuildingId,
                        PackedRoofRgb555: 0,
                        Reserved: reserved,
                        TileIdx: tileIdx));
                }

                var pIndices = proxy.CwIndices;
                for (int ii = 0; ii < pIndices.Length; ii++)
                {
                    outIndices.Add(baseVert + (uint)pIndices[ii]);
                }
                placedBays++;
            }

            if (missingGlbs > 0)
            {
                throw new FileNotFoundException(
                    $"export-rcga-clod-input v3: {missingGlbs} kit GLB archetype(s) not found under kitsRoot '{resolvedKitsRoot}'.");
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 16);
            Span<byte> hdr = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), MagicRce2);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)outVerts.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(8, 4), (uint)outIndices.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), maxBuildingId);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), (uint)SionCityCatalog.TileCount);
            fs.Write(hdr);

            byte[] vertBuf = new byte[4096 * VertexStrideBytesV2];
            int vCursor = 0;
            while (vCursor < outVerts.Count)
            {
                int batch = Math.Min(4096, outVerts.Count - vCursor);
                for (int i = 0; i < batch; i++)
                {
                    ExportVertex v = outVerts[vCursor + i];
                    Span<byte> dst = vertBuf.AsSpan(i * VertexStrideBytesV2, VertexStrideBytesV2);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(0, 4), v.Pos.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(4, 4), v.Pos.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(8, 4), v.Pos.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(12, 4), v.Normal.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(16, 4), v.Normal.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(20, 4), v.Normal.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(24, 4), v.Uv.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(28, 4), v.Uv.Y);
                    dst[32] = v.ZoneIndex;
                    dst[33] = v.PalRaw;
                    dst[34] = v.EdgeWearAo;
                    dst[35] = v.LocalSlot;
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(36, 4), v.BuildingId);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(40, 2), v.PackedRoofRgb555);
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(42, 2), v.Reserved);
                    dst[44] = v.TileIdx;
                    dst[45] = 0;
                    dst[46] = 0;
                    dst[47] = 0;
                }
                fs.Write(vertBuf, 0, batch * VertexStrideBytesV2);
                vCursor += batch;
            }

            byte[] idxBuf = new byte[16384 * 4];
            int iCursor = 0;
            while (iCursor < outIndices.Count)
            {
                int batch = Math.Min(16384, outIndices.Count - iCursor);
                for (int i = 0; i < batch; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(idxBuf.AsSpan(i * 4, 4), outIndices[iCursor + i]);
                }
                fs.Write(idxBuf, 0, batch * 4);
                iCursor += batch;
            }

            int kitVertCount = outVerts.Count - rcgaVertCount;
            int kitTriCount = (outIndices.Count / 3) - rcgaTriCount;
            Console.WriteLine(
                $"export-rcga-clod-input (RCE2 v3) OK -> {outPath}\n" +
                $"  tiles: {nonEmptyTiles} non-empty, RCGA: {rcgaVertCount:N0}v/{rcgaTriCount:N0}t, " +
                $"Kit: {placedBays:N0} bays ({proxyCache.Count} archetypes) -> {kitVertCount:N0}v/{kitTriCount:N0}t, " +
                $"Total: {outVerts.Count:N0}v/{outIndices.Count / 3:N0}t, maxBuildingId={maxBuildingId}");
        }

        private static string ResolveKitsRoot(string mapDir, string? kitsRoot)
        {
            if (!string.IsNullOrWhiteSpace(kitsRoot))
            {
                return Path.GetFullPath(kitsRoot);
            }

            string? cur = Path.GetFullPath(mapDir);
            for (int depth = 0; depth < 8 && cur is not null; depth++)
            {
                if (Directory.Exists(Path.Combine(cur, "assets", "kits")))
                {
                    return cur;
                }
                cur = Path.GetDirectoryName(cur);
            }

            return Path.GetFullPath(Path.Combine(mapDir, "..", "..", ".."));
        }

        public static IReadOnlySet<int> ResolveReplacedLandmarkBids(string mapDir, string? kitsRoot = null)
        {
            string resolvedKitsRoot = ResolveKitsRoot(mapDir, kitsRoot);
            if (!TryFindSionKitsDir(resolvedKitsRoot, out string sionKitsDir))
            {
                throw new DirectoryNotFoundException(
                    $"export-rcga-clod-input: could not locate Sion 'landmarks' directory under kitsRoot '{resolvedKitsRoot}' (mapDir='{mapDir}').");
            }

            string landmarksRoot = Path.Combine(sionKitsDir, "landmarks");
            string[] landmarkDirs = Directory.GetDirectories(landmarksRoot);
            Array.Sort(landmarkDirs, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < landmarkDirs.Length; i++)
            {
                string manifestPath = Path.Combine(landmarkDirs[i], "placements.json");
                if (!File.Exists(manifestPath))
                {
                    throw new FileNotFoundException(
                        $"export-rcga-clod-input: expected landmark placements manifest '{manifestPath}' was not found.",
                        manifestPath);
                }
            }

            var replacedBids = SionKitCatalog.DiscoverReplacedLandmarkBids(sionKitsDir);
            if (landmarkDirs.Length > 0 && replacedBids.Count == 0)
            {
                throw new InvalidDataException(
                    $"export-rcga-clod-input: landmark manifests under '{landmarksRoot}' yielded zero replaced building IDs.");
            }
            return replacedBids;
        }

        private static bool TryResolveReplacedLandmarkBids(
            string mapDir,
            string? kitsRoot,
            out IReadOnlySet<int> replacedBids)
        {
            string resolvedKitsRoot = ResolveKitsRoot(mapDir, kitsRoot);
            if (!TryFindSionKitsDir(resolvedKitsRoot, out string sionKitsDir))
            {
                replacedBids = new HashSet<int>();
                return false;
            }
            replacedBids = SionKitCatalog.DiscoverReplacedLandmarkBids(sionKitsDir);
            return true;
        }

        private static bool TryFindSionKitsDir(string resolvedKitsRoot, out string sionKitsDir)
        {
            string[] candidates =
            {
                Path.Combine(resolvedKitsRoot, "assets", "kits", "sion"),
                Path.Combine(resolvedKitsRoot, "kits", "sion"),
                Path.Combine(resolvedKitsRoot, "sion"),
                resolvedKitsRoot,
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (Directory.Exists(Path.Combine(candidates[i], "landmarks")))
                {
                    sionKitsDir = candidates[i];
                    return true;
                }
            }
            sionKitsDir = string.Empty;
            return false;
        }

        private static string ResolveKitGlbPath(string kitsRoot, string relativeGlbPath)
        {
            string normalized = relativeGlbPath.Replace('/', Path.DirectorySeparatorChar);
            string direct = Path.Combine(kitsRoot, normalized);
            if (File.Exists(direct))
            {
                return direct;
            }

            const string assetsPrefix = "assets/";
            if (relativeGlbPath.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string withoutAssets = relativeGlbPath.Substring(assetsPrefix.Length).Replace('/', Path.DirectorySeparatorChar);
                string alt = Path.Combine(kitsRoot, withoutAssets);
                if (File.Exists(alt))
                {
                    return alt;
                }
            }

            const string kitsPrefix = "assets/kits/";
            if (relativeGlbPath.StartsWith(kitsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string withoutKits = relativeGlbPath.Substring(kitsPrefix.Length).Replace('/', Path.DirectorySeparatorChar);
                string alt = Path.Combine(kitsRoot, withoutKits);
                if (File.Exists(alt))
                {
                    return alt;
                }
            }

            return direct;
        }

        private static float SlotMergeEps(byte slot) => slot switch
        {
            11 => 0.16f, // merge multi-pane glass inside one window opening
            30 => 0.04f, // keep left/right shutters distinct
            31 or 8 or 0 => 0.25f, // unify wall/plinth
            _ => 0.08f,
        };

        private static float SlotImportance(byte slot) => slot switch
        {
            11 => 2.8f, // window_glass
            30 => 2.6f, // shutter_primary
            29 => 2.2f, // awning_primary
            31 or 8 or 0 => 1.5f, // wall_primary / concrete_slab / plinth_stone
            10 => 1.4f, // stone_trim
            _ => 0.85f,
        };

        private static float AxisImportance(byte axis) => axis switch
        {
            0 => 2.5f, // +Z front facade
            5 => 1.25f, // -Y protruding soffit (only survives cull on non-flat or protruding bays)
            4 => 1.15f, // +Y top / roof / cornice
            2 or 3 => 1.0f, // +X / -X sides
            _ => 0.7f, // -Z back
        };

        private static int CandTier(in ProxyQuadCand q)
        {
            if (q.Axis == 0 && q.KitSlot == 11 && q.Area >= 0.08) return 0; // +Z window glass
            if (q.KitSlot == 11 && q.Area >= 0.08) return 1; // non-+Z primary window glass (e.g. HVAC skylight)
            if (q.Axis == 0 && (q.KitSlot == 31 || q.KitSlot == 8 || q.KitSlot == 0) && q.Area >= 5.0) return 2; // +Z primary wall
            return 3;
        }

        private static SimplifiedKitMesh BuildSimplifiedKitProxy(DecodedKitMesh decoded, bool isFlatWall)
        {
            if (decoded.IsEmpty)
            {
                return SimplifiedKitMesh.Empty;
            }

            var pos = decoded.Positions;
            var cols = decoded.ColorsRgba;
            var idx = decoded.CwIndices;

            var slotAxisBuckets = new Dictionary<byte, List<ProxyQuadCand>[]>();
            double wallFrontZSum = 0.0;
            double wallFrontArea = 0.0;

            for (int ii = 0; ii + 2 < idx.Length; ii += 3)
            {
                int ia = idx[ii + 0];
                int ib = idx[ii + 1];
                int ic = idx[ii + 2];
                Vector3 va = pos[ia];
                Vector3 vb = pos[ib];
                Vector3 vc = pos[ic];

                // CW winding: outward normal is Cross(vc - va, vb - va)
                Vector3 cross = Vector3.Cross(vc - va, vb - va);
                float clen = cross.Length();
                if (clen <= 1e-7f)
                {
                    continue;
                }

                double area = 0.5 * clen;
                Vector3 n = cross / clen;
                float ax = MathF.Abs(n.X);
                float ay = MathF.Abs(n.Y);
                float az = MathF.Abs(n.Z);

                byte axis;
                if (az >= ax && az >= ay) axis = n.Z >= 0f ? (byte)0 : (byte)1;
                else if (ax >= ay) axis = n.X >= 0f ? (byte)2 : (byte)3;
                else axis = n.Y >= 0f ? (byte)4 : (byte)5;

                int rawG = Math.Clamp((int)MathF.Round(cols[ia].Y * 255f), 0, 255);
                byte slot = (byte)(rawG & 31);

                if (slot is 31 or 8 or 0 && n.Z >= 0.45f)
                {
                    float triZ = (va.Z + vb.Z + vc.Z) / 3f;
                    wallFrontZSum += triZ * area;
                    wallFrontArea += area;
                }

                static void ProjectUv(in Vector3 v, byte axIdx, out float u, out float vv, out float w)
                {
                    if (axIdx <= 1) { u = v.X; vv = v.Y; w = v.Z; }
                    else if (axIdx <= 3) { u = v.Z; vv = v.Y; w = v.X; }
                    else { u = v.X; vv = v.Z; w = v.Y; }
                }

                ProjectUv(in va, axis, out float ua, out float va2, out float wa);
                ProjectUv(in vb, axis, out float ub, out float vb2, out float wb);
                ProjectUv(in vc, axis, out float uc, out float vc2, out float wc);

                double avgAo = ((double)cols[ia].Z + cols[ib].Z + cols[ic].Z) * (255.0 / 3.0);

                var q = new ProxyQuadCand
                {
                    KitSlot = slot,
                    Axis = axis,
                    UMin = MathF.Min(ua, MathF.Min(ub, uc)),
                    UMax = MathF.Max(ua, MathF.Max(ub, uc)),
                    VMin = MathF.Min(va2, MathF.Min(vb2, vc2)),
                    VMax = MathF.Max(va2, MathF.Max(vb2, vc2)),
                    WMin = MathF.Min(wa, MathF.Min(wb, wc)),
                    WMax = MathF.Max(wa, MathF.Max(wb, wc)),
                    Area = area,
                    AoWeighted = avgAo * area,
                };

                if (!slotAxisBuckets.TryGetValue(slot, out var buckets))
                {
                    buckets = new List<ProxyQuadCand>[6];
                    for (int a = 0; a < 6; a++) buckets[a] = new List<ProxyQuadCand>();
                    slotAxisBuckets[slot] = buckets;
                }
                buckets[axis].Add(q);
            }

            bool hasWallFront = wallFrontArea > 0.05;
            float wallFrontZ = hasWallFront ? (float)(wallFrontZSum / wallFrontArea) : 0f;
            float baseWallZ = MathF.Max(wallFrontZ, 0.025f);

            var allCands = new List<ProxyQuadCand>(32);
            var frontGlassRects = new List<ProxyQuadCand>(8);

            var sortedSlots = new List<byte>(slotAxisBuckets.Keys);
            sortedSlots.Sort();
            foreach (byte slot in sortedSlots)
            {
                var buckets = slotAxisBuckets[slot];
                float eps = SlotMergeEps(slot);
                for (byte axis = 0; axis < 6; axis++)
                {
                    var list = buckets[axis];
                    if (list.Count == 0) continue;

                    bool mergedAny = true;
                    while (mergedAny && list.Count > 1)
                    {
                        mergedAny = false;
                        for (int i = 0; i < list.Count; i++)
                        {
                            var qi = list[i];
                            for (int j = i + 1; j < list.Count;)
                            {
                                var qj = list[j];
                                bool overlapU = (qi.UMin - eps <= qj.UMax) && (qj.UMin - eps <= qi.UMax);
                                bool overlapV = (qi.VMin - eps <= qj.VMax) && (qj.VMin - eps <= qi.VMax);
                                bool overlapW = (qi.WMin - 0.35f <= qj.WMax) && (qj.WMin - 0.35f <= qi.WMax);
                                if (overlapU && overlapV && overlapW)
                                {
                                    qi.UMin = MathF.Min(qi.UMin, qj.UMin);
                                    qi.UMax = MathF.Max(qi.UMax, qj.UMax);
                                    qi.VMin = MathF.Min(qi.VMin, qj.VMin);
                                    qi.VMax = MathF.Max(qi.VMax, qj.VMax);
                                    qi.WMin = MathF.Min(qi.WMin, qj.WMin);
                                    qi.WMax = MathF.Max(qi.WMax, qj.WMax);
                                    qi.Area += qj.Area;
                                    qi.AoWeighted += qj.AoWeighted;
                                    list[i] = qi;
                                    list.RemoveAt(j);
                                    mergedAny = true;
                                }
                                else
                                {
                                    j++;
                                }
                            }
                        }
                    }

                    for (int i = 0; i < list.Count; i++)
                    {
                        var q = list[i];
                        bool isGlass = q.KitSlot == 11;
                        // Cull -Z back faces ONLY on flat wall-mounted archetypes (facing inside the building wall);
                        // freestanding props (chimney, dormer, hvac, loading_canopy, chamfer_loggia, pilasters, cornices) keep -Z.
                        if (isFlatWall && q.Axis == 1)
                        {
                            continue;
                        }
                        // On flat wall bays, cull flush +X/-X/-Y bay-edge strips buried against adjacent bays,
                        // while keeping visible protruding side/soffit returns (balconies, arcade_colonnade, office_entry).
                        if (isFlatWall && !isGlass && q.Axis is 2 or 3 or 5)
                        {
                            float zMin = q.Axis is 2 or 3 ? q.UMin : q.VMin;
                            float zMax = q.Axis is 2 or 3 ? q.UMax : q.VMax;
                            bool protrudes = (zMax - wallFrontZ) >= 0.22f && (zMax - zMin) >= 0.22f;
                            if (!protrudes)
                            {
                                continue;
                            }
                        }
                        if (!isGlass && q.Axis > 0 && q.Area < 0.08)
                        {
                            continue;
                        }
                        if (!isGlass && ((q.UMax - q.UMin) < 0.03f || (q.VMax - q.VMin) < 0.03f || q.Area < 0.015))
                        {
                            continue;
                        }
                        q.Score = (float)q.Area * SlotImportance(q.KitSlot) * AxisImportance(q.Axis);
                        if (q.Axis == 0 && isGlass)
                        {
                            frontGlassRects.Add(q);
                        }
                        allCands.Add(q);
                    }
                }
            }

            // Never emit a solid merged AABB for hollow frame/trim slots (10, 18, 24, 20) if it overlaps a +Z slot 11 glass opening
            if (frontGlassRects.Count > 0)
            {
                allCands.RemoveAll(q =>
                {
                    if (q.Axis != 0) return false;
                    if (q.KitSlot is not (10 or 18 or 24 or 20)) return false;
                    for (int gi = 0; gi < frontGlassRects.Count; gi++)
                    {
                        var g = frontGlassRects[gi];
                        float iu = MathF.Min(q.UMax, g.UMax) - MathF.Max(q.UMin, g.UMin);
                        float iv = MathF.Min(q.VMax, g.VMax) - MathF.Max(q.VMin, g.VMin);
                        if (iu > 0.01f && iv > 0.01f)
                        {
                            return true;
                        }
                    }
                    return false;
                });
            }

            allCands.Sort((a, b) =>
            {
                int ta = CandTier(in a);
                int tb = CandTier(in b);
                if (ta != tb) return ta.CompareTo(tb);
                int sc = b.Score.CompareTo(a.Score);
                if (sc != 0) return sc;
                if (a.KitSlot != b.KitSlot) return a.KitSlot.CompareTo(b.KitSlot);
                if (a.Axis != b.Axis) return a.Axis.CompareTo(b.Axis);
                int uCmp = a.UMin.CompareTo(b.UMin);
                return uCmp != 0 ? uCmp : a.VMin.CompareTo(b.VMin);
            });

            var proxyVerts = new List<SimplifiedKitVertex>(MaxSimplifiedBayQuads * 4);
            var proxyTris = new List<int>(MaxSimplifiedBayQuads * 6);
            var placedFrontQuads = new List<PlacedFrontQuad>(MaxSimplifiedBayQuads);

            int emitLimit = Math.Min(allCands.Count, MaxSimplifiedBayQuads);
            for (int qi = 0; qi < emitLimit; qi++)
            {
                var q = allCands[qi];
                bool isPosAxis = q.Axis is 0 or 2 or 4;
                float w = isPosAxis ? q.WMax : q.WMin;

                // Layer +Z facade features strictly proud of CityRcga (baseWallZ >= +0.025m) with
                // >= 20 mm monotonic per-slot Z layers so worst-case diagonal per-tile X/Z quantization
                // (~5.49 mm on tile 189) preserves >= 14.5 mm >= 12 mm clearance without Z-fighting.
                if (q.Axis == 0)
                {
                    bool mustStayBehindGlass = false;
                    if (hasWallFront || frontGlassRects.Count > 0)
                    {
                        switch (q.KitSlot)
                        {
                            case 0: w = baseWallZ + 0.0f * MinFrontLayerGapM; mustStayBehindGlass = true; break;
                            case 31: w = baseWallZ + 1.0f * MinFrontLayerGapM; mustStayBehindGlass = true; break;
                            case 8: w = baseWallZ + 2.0f * MinFrontLayerGapM; mustStayBehindGlass = true; break;
                            case 18:
                            case 24:
                            case 20:
                            case 10: w = baseWallZ + 3.0f * MinFrontLayerGapM; mustStayBehindGlass = true; break;
                            case 30:
                            {
                                bool overlapsGlass = false;
                                for (int gi = 0; gi < frontGlassRects.Count; gi++)
                                {
                                    var g = frontGlassRects[gi];
                                    float iu = MathF.Min(q.UMax, g.UMax) - MathF.Max(q.UMin, g.UMin);
                                    float iv = MathF.Min(q.VMax, g.VMax) - MathF.Max(q.VMin, g.VMin);
                                    if (iu > 0.01f && iv > 0.01f)
                                    {
                                        overlapsGlass = true;
                                        break;
                                    }
                                }
                                w = overlapsGlass
                                    ? (baseWallZ + 4.0f * MinFrontLayerGapM)
                                    : (baseWallZ + 6.0f * MinFrontLayerGapM);
                                mustStayBehindGlass = overlapsGlass;
                                break;
                            }
                            case 11: w = baseWallZ + 5.0f * MinFrontLayerGapM; break;
                            case 29: w = MathF.Max(q.WMax, baseWallZ + 7.0f * MinFrontLayerGapM); break;
                            default: w = baseWallZ + 3.0f * MinFrontLayerGapM; mustStayBehindGlass = true; break;
                        }
                    }

                    float glassCeiling = float.MaxValue;
                    if (mustStayBehindGlass)
                    {
                        for (int pi = 0; pi < placedFrontQuads.Count; pi++)
                        {
                            var p = placedFrontQuads[pi];
                            if (p.Slot != 11) continue;
                            float iu = MathF.Min(q.UMax, p.UMax) - MathF.Max(q.UMin, p.UMin);
                            float iv = MathF.Min(q.VMax, p.VMax) - MathF.Max(q.VMin, p.VMin);
                            if (iu > 0.005f && iv > 0.005f)
                            {
                                glassCeiling = MathF.Min(glassCeiling, p.W - MinFrontLayerGapM);
                            }
                        }
                    }

                    bool CollidesInZ(float candW)
                    {
                        if (mustStayBehindGlass && candW > glassCeiling)
                        {
                            return true;
                        }
                        for (int pi = 0; pi < placedFrontQuads.Count; pi++)
                        {
                            var p = placedFrontQuads[pi];
                            float iu = MathF.Min(q.UMax, p.UMax) - MathF.Max(q.UMin, p.UMin);
                            float iv = MathF.Min(q.VMax, p.VMax) - MathF.Max(q.VMin, p.VMin);
                            if (iu > 0.005f && iv > 0.005f && MathF.Abs(candW - p.W) < MinFrontLayerGapM)
                            {
                                return true;
                            }
                        }
                        return false;
                    }

                    if (CollidesInZ(w))
                    {
                        bool placed = false;
                        float baseW = w;
                        for (int step = 1; step <= 16; step++)
                        {
                            float up = baseW + MinFrontLayerGapM * step;
                            if (!CollidesInZ(up))
                            {
                                w = up;
                                placed = true;
                                break;
                            }
                        }
                        if (!placed)
                        {
                            for (int step = 1; step <= 16; step++)
                            {
                                float dn = baseW - MinFrontLayerGapM * step;
                                if (dn >= baseWallZ && !CollidesInZ(dn))
                                {
                                    w = dn;
                                    placed = true;
                                    break;
                                }
                            }
                        }
                    }

                    placedFrontQuads.Add(new PlacedFrontQuad(q.UMin, q.UMax, q.VMin, q.VMax, w, q.KitSlot));
                }

                byte aoByte = (byte)Math.Clamp((int)Math.Round(q.AoWeighted / Math.Max(q.Area, 1e-6)), 64, 255);
                float u0 = q.UMin, u1 = q.UMax, v0 = q.VMin, v1 = q.VMax;

                Vector3 n;
                Vector3 p0, p1, p2, p3;
                switch (q.Axis)
                {
                    case 0: // +Z
                        n = Vector3.UnitZ;
                        p0 = new Vector3(u0, v0, w);
                        p1 = new Vector3(u1, v0, w);
                        p2 = new Vector3(u1, v1, w);
                        p3 = new Vector3(u0, v1, w);
                        break;
                    case 1: // -Z
                        n = -Vector3.UnitZ;
                        p0 = new Vector3(u1, v0, w);
                        p1 = new Vector3(u0, v0, w);
                        p2 = new Vector3(u0, v1, w);
                        p3 = new Vector3(u1, v1, w);
                        break;
                    case 2: // +X (u=z, v=y)
                        n = Vector3.UnitX;
                        p0 = new Vector3(w, v0, u1);
                        p1 = new Vector3(w, v0, u0);
                        p2 = new Vector3(w, v1, u0);
                        p3 = new Vector3(w, v1, u1);
                        break;
                    case 3: // -X (u=z, v=y)
                        n = -Vector3.UnitX;
                        p0 = new Vector3(w, v0, u0);
                        p1 = new Vector3(w, v0, u1);
                        p2 = new Vector3(w, v1, u1);
                        p3 = new Vector3(w, v1, u0);
                        break;
                    case 4: // +Y (u=x, v=z)
                        n = Vector3.UnitY;
                        p0 = new Vector3(u0, w, v1);
                        p1 = new Vector3(u1, w, v1);
                        p2 = new Vector3(u1, w, v0);
                        p3 = new Vector3(u0, w, v0);
                        break;
                    default: // 5: -Y (u=x, v=z)
                        n = -Vector3.UnitY;
                        p0 = new Vector3(u0, w, v0);
                        p1 = new Vector3(u1, w, v0);
                        p2 = new Vector3(u1, w, v1);
                        p3 = new Vector3(u0, w, v1);
                        break;
                }

                int baseV = proxyVerts.Count;
                proxyVerts.Add(new SimplifiedKitVertex(p0, n, new Vector2(u0, v0), q.KitSlot, aoByte));
                proxyVerts.Add(new SimplifiedKitVertex(p1, n, new Vector2(u1, v0), q.KitSlot, aoByte));
                proxyVerts.Add(new SimplifiedKitVertex(p2, n, new Vector2(u1, v1), q.KitSlot, aoByte));
                proxyVerts.Add(new SimplifiedKitVertex(p3, n, new Vector2(u0, v1), q.KitSlot, aoByte));

                // CW winding (matching BuildRcgaTile and SionKitGlbDecoder.CwIndices)
                proxyTris.Add(baseV + 0);
                proxyTris.Add(baseV + 2);
                proxyTris.Add(baseV + 1);
                proxyTris.Add(baseV + 0);
                proxyTris.Add(baseV + 3);
                proxyTris.Add(baseV + 2);
            }

            return proxyVerts.Count == 0
                ? SimplifiedKitMesh.Empty
                : new SimplifiedKitMesh(proxyVerts.ToArray(), proxyTris.ToArray());
        }

        public static void AuditSimplifiedKitArchetypes(
            string mapDir,
            string? kitsRoot,
            out int archetypeCount,
            out int maxTrisPerBay,
            out float minGlassWallGapM,
            out float minAnyFrontLayerGapM)
        {
            string resolvedKitsRoot = ResolveKitsRoot(mapDir, kitsRoot);
            var replacedBids = ResolveReplacedLandmarkBids(mapDir, resolvedKitsRoot);
            var catalog = SionCityCatalog.Load(mapDir);
            var kitBatch = SionTileMeshStaging.BuildCityKitBatch(catalog, replacedBids);
            var seen = new HashSet<(string RelPath, bool IsFlatWall)>();

            archetypeCount = 0;
            maxTrisPerBay = 0;
            minGlassWallGapM = float.MaxValue;
            minAnyFrontLayerGapM = float.MaxValue;

            for (int bi = 0; bi < kitBatch.Bays.Length; bi++)
            {
                ref readonly var bay = ref kitBatch.Bays[bi];
                bool isFlatWall = (bay.Flags & SionTileMeshStaging.CityKitFlagFlatWallRole) != 0;
                if (!seen.Add((bay.RelativeGlbPath, isFlatWall)))
                {
                    continue;
                }

                string glbFullPath = ResolveKitGlbPath(resolvedKitsRoot, bay.RelativeGlbPath);
                var decoded = SionKitGlbDecoder.DecodeFile(glbFullPath);
                var proxy = BuildSimplifiedKitProxy(decoded, isFlatWall);
                archetypeCount++;

                int tris = proxy.CwIndices.Length / 3;
                if (tris > maxTrisPerBay)
                {
                    maxTrisPerBay = tris;
                }

                // Collect +Z quads (4 vertices per quad)
                var frontQuads = new List<(float X0, float X1, float Y0, float Y1, float Z, byte Slot)>();
                for (int vi = 0; vi + 3 < proxy.Vertices.Length; vi += 4)
                {
                    var v0 = proxy.Vertices[vi];
                    if (v0.Normal.Z < 0.9f)
                    {
                        continue;
                    }
                    var v1 = proxy.Vertices[vi + 1];
                    var v2 = proxy.Vertices[vi + 2];
                    var v3 = proxy.Vertices[vi + 3];
                    float x0 = MathF.Min(MathF.Min(v0.Pos.X, v1.Pos.X), MathF.Min(v2.Pos.X, v3.Pos.X));
                    float x1 = MathF.Max(MathF.Max(v0.Pos.X, v1.Pos.X), MathF.Max(v2.Pos.X, v3.Pos.X));
                    float y0 = MathF.Min(MathF.Min(v0.Pos.Y, v1.Pos.Y), MathF.Min(v2.Pos.Y, v3.Pos.Y));
                    float y1 = MathF.Max(MathF.Max(v0.Pos.Y, v1.Pos.Y), MathF.Max(v2.Pos.Y, v3.Pos.Y));
                    frontQuads.Add((x0, x1, y0, y1, v0.Pos.Z, v0.KitSlot));
                }

                for (int i = 0; i < frontQuads.Count; i++)
                {
                    for (int j = i + 1; j < frontQuads.Count; j++)
                    {
                        var a = frontQuads[i];
                        var b = frontQuads[j];
                        float ix = MathF.Min(a.X1, b.X1) - MathF.Max(a.X0, b.X0);
                        float iy = MathF.Min(a.Y1, b.Y1) - MathF.Max(a.Y0, b.Y0);
                        if (ix <= 0.005f || iy <= 0.005f)
                        {
                            continue;
                        }
                        float dz = MathF.Abs(a.Z - b.Z);
                        if (dz < minAnyFrontLayerGapM)
                        {
                            minAnyFrontLayerGapM = dz;
                        }
                        if (a.Slot == 11 && b.Slot is 0 or 31 or 8)
                        {
                            float gap = a.Z - b.Z;
                            if (gap < minGlassWallGapM) minGlassWallGapM = gap;
                        }
                        else if (b.Slot == 11 && a.Slot is 0 or 31 or 8)
                        {
                            float gap = b.Z - a.Z;
                            if (gap < minGlassWallGapM) minGlassWallGapM = gap;
                        }
                    }
                }
            }
        }

        public static void InspectSimplifiedKitProxy(
            string glbPath,
            bool isFlatWall,
            out int triCount,
            out double negZArea,
            out double glassArea,
            out double sideAndSoffitArea)
        {
            var decoded = SionKitGlbDecoder.DecodeFile(glbPath);
            var proxy = BuildSimplifiedKitProxy(decoded, isFlatWall);
            triCount = proxy.CwIndices.Length / 3;
            negZArea = 0.0;
            glassArea = 0.0;
            sideAndSoffitArea = 0.0;

            for (int ii = 0; ii + 2 < proxy.CwIndices.Length; ii += 3)
            {
                var va = proxy.Vertices[proxy.CwIndices[ii + 0]];
                var vb = proxy.Vertices[proxy.CwIndices[ii + 1]];
                var vc = proxy.Vertices[proxy.CwIndices[ii + 2]];
                double area = 0.5 * Vector3.Cross(vc.Pos - va.Pos, vb.Pos - va.Pos).Length();
                if (va.Normal.Z < -0.9f) negZArea += area;
                if (va.KitSlot == 11) glassArea += area;
                if (MathF.Abs(va.Normal.X) > 0.9f || va.Normal.Y < -0.9f) sideAndSoffitArea += area;
            }
        }
    }
}
