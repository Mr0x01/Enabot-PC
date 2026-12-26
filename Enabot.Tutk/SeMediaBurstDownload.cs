namespace Enabot.Tutk;

internal static class SeMediaBurstDownload
{
    public const byte Opcode = 16;
    private const int EndOfFile = 6;
    private const int MaximumFileBytes = int.MaxValue;

    public static async Task<long> CopyAsync(
        Stream output,
        byte fileSession,
        long? expectedSize,
        Func<int, CancellationToken, Task> sendBurst,
        Func<CancellationToken, Task<SeMediaPacket>> readPacket,
        Action<long> reportProgress,
        CancellationToken cancellationToken)
    {
        if (expectedSize > MaximumFileBytes)
            throw new InvalidDataException("File exceeds download limit.");

        long receivedBytes = 0;
        var burstStart = 0;
        await sendBurst(burstStart, cancellationToken).ConfigureAwait(false);
        for (var chunk = 0; chunk < 2_000_000; chunk++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SeMediaPacket packet;
            try
            {
                packet = await readPacket(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (receivedBytes > burstStart)
            {
                // Some firmware may stop sending before marking the burst complete.
                // Resume only after the receive timeout and only if the last burst made progress.
                burstStart = checked((int)receivedBytes);
                await sendBurst(burstStart, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (packet.IsNak)
            {
                if (packet.ErrorCode != EndOfFile)
                    throw new IOException($"Robot rejected file read. Code={packet.ErrorCode}.");
                if (receivedBytes == 0 || (expectedSize is > 0 && receivedBytes != expectedSize))
                    throw new EndOfStreamException($"Incomplete file. Received  {receivedBytes} / {expectedSize?.ToString() ?? "unknown"} bytes.");
                return receivedBytes;
            }
            if (!packet.IsAck || packet.Session != fileSession)
                throw new InvalidDataException("Invalid file chunk.");
            if (packet.PayloadLength == 0)
            {
                if (receivedBytes > 0 && receivedBytes == expectedSize && packet.Offset == receivedBytes)
                    return receivedBytes;
                throw new InvalidDataException("Empty chunk. Size unverified.");
            }

            var endOffset = (long)packet.Offset + packet.PayloadLength;
            if (endOffset <= receivedBytes)
                continue; // Fully repeated chunk after a burst resumes.
            if (packet.Offset != receivedBytes)
                throw new InvalidDataException($"Unexpected chunk offset. Expected  {receivedBytes}, received {packet.Offset}.");
            if (endOffset > MaximumFileBytes || (expectedSize is > 0 && endOffset > expectedSize))
                throw new InvalidDataException("Download exceeds expected size or limit.");

            await output.WriteAsync(packet.Payload, cancellationToken).ConfigureAwait(false);
            receivedBytes = endOffset;
            reportProgress(receivedBytes);

            if (packet.BurstComplete != 0)
            {
                burstStart = checked((int)receivedBytes);
                await sendBurst(burstStart, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidDataException("Too many file chunks.");
    }
}
