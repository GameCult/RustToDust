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
        public const int VertexStrideBytes = 44;

        private readonly record struct ExportVertex(
            Vector3 Pos,
            Vector3 Normal,
            Vector2 Uv,
            byte ZoneIndex,
            byte PalRaw,
            byte EdgeWearAo,
            byte LocalSlot,
            uint BuildingId,
            ushort PackedRoofRgb555);

        public static int Run(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench export-rcga-clod-input --map-dir <dir> --out <path.rcgaexp>");
                return 0;
            }

            string? mapDir = null;
            string? outPath = null;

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

            try
            {
                Export(mapDir, outPath);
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

            var outVerts = new List<ExportVertex>(1 << 20);
            var outIndices = new List<uint>(1 << 21);
            uint maxBuildingId = 0;
            int nonEmptyTiles = 0;
            int skippedDegenerateTris = 0;

            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    var staged = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz);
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
    }
}
