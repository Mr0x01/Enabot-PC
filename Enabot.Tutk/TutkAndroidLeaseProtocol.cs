using System.Buffers.Binary;

namespace Enabot.Tutk;

/// <summary>
/// Pure protocol helpers and lifecycle guards for the Android TUTK lease
/// controls.  Keeping these operations free of native calls makes the wire
/// layout and the start/stop invariants independently testable.
/// </summary>
internal static class TutkAndroidLeaseProtocol
{
    public static byte[] CreateEightZeroPayload() => new byte[8];

    public static (int Status, uint UserId) ParseHeartbeatResponse(
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8)
            throw new ArgumentException(
                "39223 response requires at least 8 bytes.", nameof(payload));

        return (
            BinaryPrimitives.ReadInt32LittleEndian(payload[..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4)));
    }
}

/// <summary>
/// Prevents duplicate heartbeat tasks and reserves the single Android stop
/// control for one session.  The player uses this guard across its async
/// heartbeat and synchronous Dispose paths.
/// </summary>
internal sealed class TutkAndroidLeaseLifecycle
{
    private int _heartbeatStarted;
    private int _stopping;
    private int _stopReserved;

    public bool TryStartHeartbeat()
    {
        if (Volatile.Read(ref _stopping) != 0)
            return false;

        return Interlocked.CompareExchange(ref _heartbeatStarted, 1, 0) == 0;
    }

    public bool CanSendHeartbeat =>
        Volatile.Read(ref _stopping) == 0 &&
        Volatile.Read(ref _heartbeatStarted) != 0;

    public void BeginStop() => Volatile.Write(ref _stopping, 1);

    public bool TryReserveStop() =>
        Interlocked.CompareExchange(ref _stopReserved, 1, 0) == 0;
}
