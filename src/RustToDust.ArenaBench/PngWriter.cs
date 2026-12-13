using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace RustToDust.ArenaBench
{
    /// <summary>
    /// Minimal pure-C# North-at-top RGB24 PNG writer backed by System.IO.Compression.ZLibStream.
    /// Row 0 is the top edge (North / -Z).
    /// </summary>
    public static class PngWriter
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static void WriteRgb24(string path, int width, int height, ReadOnlySpan<byte> rgb24)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var fs = File.Create(path);
            WriteRgb24(fs, width, height, rgb24);
        }

        public static void WriteRgb24(Stream output, int width, int height, ReadOnlySpan<byte> rgb24)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            int expectedBytes = checked(width * height * 3);
            if (rgb24.Length < expectedBytes)
            {
                throw new ArgumentException($"RGB24 buffer too small: {rgb24.Length} < {expectedBytes}.", nameof(rgb24));
            }

            output.Write(PngSignature);

            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(0, 4), width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
            ihdr[8] = 8;  // bit depth
            ihdr[9] = 2;  // color type: truecolor RGB
            ihdr[10] = 0; // compression: zlib
            ihdr[11] = 0; // filter method
            ihdr[12] = 0; // interlace: none
            WriteChunk(output, "IHDR"u8, ihdr);

            using var idatMs = new MemoryStream(Math.Max(1024, expectedBytes / 8));
            using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                int rowStride = width * 3;
                byte[] scanline = new byte[1 + rowStride];
                scanline[0] = 0; // Filter type 0: None
                for (int y = 0; y < height; y++)
                {
                    rgb24.Slice(y * rowStride, rowStride).CopyTo(scanline.AsSpan(1));
                    zlib.Write(scanline, 0, scanline.Length);
                }
            }
            WriteChunk(output, "IDAT"u8, idatMs.GetBuffer().AsSpan(0, (int)idatMs.Length));
            WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        }

        private static void WriteChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
        {
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
            output.Write(lenBuf);
            output.Write(chunkType);
            if (!data.IsEmpty)
            {
                output.Write(data);
            }
            uint crc = ComputeCrc32(chunkType, data);
            Span<byte> crcBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
            output.Write(crcBuf);
        }

        public static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < type.Length; i++)
                crc = CrcTable[(crc ^ type[i]) & 0xFF] ^ (crc >> 8);
            for (int i = 0; i < data.Length; i++)
                crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                table[n] = c;
            }
            return table;
        }
    }
}
