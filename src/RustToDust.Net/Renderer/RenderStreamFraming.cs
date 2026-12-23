using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking.Quic;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// Chunked, backpressure-safe framing over <see cref="QuicStream"/>.
    /// Never calls synchronous <c>QuicStream.SendFramed</c> (which throws on outbound backpressure
    /// for multi-megabyte payloads); instead splits payloads &gt; <see cref="ChunkPayloadBytes"/>
    /// into <c>[MsgSeq:u32, ChunkIdx:u16, ChunkCount:u16, TotalLen:u32, ChunkBytes...]</c>,
    /// wraps each chunk with <see cref="CultNetQuicFrameCodec.EncodeFrame"/>, and sends via
    /// <see cref="QuicStream.SendAsync"/>.
    /// </summary>
    public static class RenderStreamFraming
    {
        public const int ChunkPayloadBytes = 256 * 1024;
        public const int MaxMessageBytes = 16 * 1024 * 1024;
        public const int ChunkHeaderBytes = 12;

        public static async Task WriteMessageAsync(
            QuicStream stream,
            uint msgSeq,
            ReadOnlyMemory<byte> payload,
            bool fin = false,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            int totalLen = payload.Length;
            if (totalLen <= 0 || totalLen > MaxMessageBytes)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming payload length {totalLen} is outside valid range [1..{MaxMessageBytes}].");
            }

            int chunkCount = (totalLen + ChunkPayloadBytes - 1) / ChunkPayloadBytes;
            if (chunkCount > ushort.MaxValue)
            {
                throw new InvalidDataException($"Chunk count {chunkCount} exceeds ushort.MaxValue.");
            }

            byte[] chunkScratch = new byte[ChunkHeaderBytes + Math.Min(ChunkPayloadBytes, totalLen)];
            for (int chunkIdx = 0; chunkIdx < chunkCount; chunkIdx++)
            {
                int offset = chunkIdx * ChunkPayloadBytes;
                int sliceLen = Math.Min(ChunkPayloadBytes, totalLen - offset);
                byte[] framed = EncodeChunkFrame(
                    chunkScratch,
                    msgSeq,
                    (ushort)chunkIdx,
                    (ushort)chunkCount,
                    (uint)totalLen,
                    payload.Span.Slice(offset, sliceLen));

                bool sendFin = fin && (chunkIdx == chunkCount - 1);
                await stream.SendAsync(framed, sendFin, ct).ConfigureAwait(false);
            }
        }

        private static byte[] EncodeChunkFrame(
            byte[] scratch,
            uint msgSeq,
            ushort chunkIdx,
            ushort chunkCount,
            uint totalLen,
            ReadOnlySpan<byte> slice)
        {
            Span<byte> chunkSpan = scratch.AsSpan(0, ChunkHeaderBytes + slice.Length);
            BinaryPrimitives.WriteUInt32BigEndian(chunkSpan[0..4], msgSeq);
            BinaryPrimitives.WriteUInt16BigEndian(chunkSpan[4..6], chunkIdx);
            BinaryPrimitives.WriteUInt16BigEndian(chunkSpan[6..8], chunkCount);
            BinaryPrimitives.WriteUInt32BigEndian(chunkSpan[8..12], totalLen);
            slice.CopyTo(chunkSpan[ChunkHeaderBytes..]);
            return CultNetQuicFrameCodec.EncodeFrame(chunkSpan);
        }

        public static async Task<(uint MsgSeq, byte[] Payload)?> ReadMessageAsync(
            QuicStream stream,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[]? first = await stream.ReadFramedAsync(ct).ConfigureAwait(false);
            if (first is null)
            {
                return null;
            }

            ParseHeader(first, out uint msgSeq, out ushort chunkIdx, out ushort chunkCount, out uint totalLen);
            if (totalLen == 0 || totalLen > MaxMessageBytes)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming rejected message with invalid TotalLen={totalLen} (max {MaxMessageBytes}).");
            }
            if (chunkCount == 0)
            {
                throw new InvalidDataException("RenderStreamFraming rejected message with ChunkCount=0.");
            }
            if (chunkIdx != 0)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming rejected out-of-order first chunk: expected ChunkIdx=0, got {chunkIdx}.");
            }

            int firstDataLen = first.Length - ChunkHeaderBytes;
            if (firstDataLen <= 0 || firstDataLen > ChunkPayloadBytes || firstDataLen > totalLen)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming rejected chunk 0 with invalid data length {firstDataLen} (TotalLen={totalLen}).");
            }

            byte[] assembled = new byte[totalLen];
            Buffer.BlockCopy(first, ChunkHeaderBytes, assembled, 0, firstDataLen);
            int written = firstDataLen;

            for (int expectedIdx = 1; expectedIdx < chunkCount; expectedIdx++)
            {
                byte[]? next = await stream.ReadFramedAsync(ct).ConfigureAwait(false);
                if (next is null)
                {
                    throw new InvalidDataException(
                        $"RenderStreamFraming truncated stream for MsgSeq={msgSeq}: received {expectedIdx}/{chunkCount} chunks.");
                }

                ParseHeader(next, out uint nSeq, out ushort nIdx, out ushort nCount, out uint nTotal);
                if (nSeq != msgSeq || nIdx != expectedIdx || nCount != chunkCount || nTotal != totalLen)
                {
                    throw new InvalidDataException(
                        $"RenderStreamFraming header mismatch on chunk {expectedIdx}: " +
                        $"expected (seq={msgSeq}, idx={expectedIdx}, count={chunkCount}, total={totalLen}), " +
                        $"got (seq={nSeq}, idx={nIdx}, count={nCount}, total={nTotal}).");
                }

                int dataLen = next.Length - ChunkHeaderBytes;
                if (dataLen <= 0 || dataLen > ChunkPayloadBytes || written + dataLen > totalLen)
                {
                    throw new InvalidDataException(
                        $"RenderStreamFraming rejected chunk {expectedIdx} with invalid data length {dataLen} (written={written}, TotalLen={totalLen}).");
                }

                Buffer.BlockCopy(next, ChunkHeaderBytes, assembled, written, dataLen);
                written += dataLen;
            }

            if (written != totalLen)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming assembled {written} bytes but header declared TotalLen={totalLen}.");
            }

            return (msgSeq, assembled);
        }

        private static void ParseHeader(
            byte[] frame,
            out uint msgSeq,
            out ushort chunkIdx,
            out ushort chunkCount,
            out uint totalLen)
        {
            if (frame.Length < ChunkHeaderBytes)
            {
                throw new InvalidDataException(
                    $"RenderStreamFraming frame too short: {frame.Length} bytes (header is {ChunkHeaderBytes} bytes).");
            }

            ReadOnlySpan<byte> span = frame;
            msgSeq = BinaryPrimitives.ReadUInt32BigEndian(span[0..4]);
            chunkIdx = BinaryPrimitives.ReadUInt16BigEndian(span[4..6]);
            chunkCount = BinaryPrimitives.ReadUInt16BigEndian(span[6..8]);
            totalLen = BinaryPrimitives.ReadUInt32BigEndian(span[8..12]);
        }
    }
}
