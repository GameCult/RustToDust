namespace RustToDust.Net
{
    public readonly record struct QuicTransportStatsSnapshot(
        long PacketsDropped,
        int ActiveConnections,
        long BytesSent,
        long BytesReceived,
        long DatagramsSent,
        long DatagramsReceived,
        long DatagramsDroppedOversize);
}
