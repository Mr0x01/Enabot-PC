using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Enabot.Tutk;

/// <summary>
/// Parser for the common TUTK 4.x St_SInfoEx wire layout. The native API still
/// receives cb=0xA0 in this project; these offsets only describe the fields
/// read from the returned buffer.
/// </summary>
internal static class TutkSessionInfoProtocol
{
    public const int MinimumBufferSize = 154;

    public static TutkSessionInfoWireData Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < MinimumBufferSize)
            throw new ArgumentException(
                $"St_SInfoEx buffer requires at least {MinimumBufferSize} bytes.", nameof(buffer));

        var remoteIp = ReadAsciiCString(buffer, 27, 47);
        var remoteWanIp = ReadAsciiCString(buffer, 104, 47);
        return new TutkSessionInfoWireData(
            Size: checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4])),
            Mode: buffer[4],
            CorD: unchecked((sbyte)buffer[5]),
            RemoteIp: string.IsNullOrWhiteSpace(remoteIp) ? null : remoteIp,
            RemotePort: BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(74, 2)),
            TxPacketCount: BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(76, 4)),
            RxPacketCount: BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(80, 4)),
            IotcVersion: BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(84, 4)),
            VendorId: BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(88, 2)),
            ProductId: BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(90, 2)),
            GroupId: BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(92, 2)),
            Secure: buffer[94] != 0,
            LocalNatType: buffer[95],
            RemoteNatType: buffer[96],
            RelayType: buffer[97],
            NetState: BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(100, 4)),
            RemoteWanIp: string.IsNullOrWhiteSpace(remoteWanIp) ? null : remoteWanIp,
            RemoteWanPort: BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(152, 2)));
    }

    private static string ReadAsciiCString(
        ReadOnlySpan<byte> buffer, int offset, int maximumLength)
    {
        var end = offset;
        var limit = Math.Min(buffer.Length, offset + maximumLength);
        while (end < limit && buffer[end] != 0)
            end++;
        return Encoding.ASCII.GetString(buffer.Slice(offset, end - offset));
    }
}

internal sealed record TutkSessionInfoWireData(
    int Size,
    int Mode,
    int CorD,
    string? RemoteIp,
    int RemotePort,
    uint TxPacketCount,
    uint RxPacketCount,
    uint IotcVersion,
    int VendorId,
    int ProductId,
    int GroupId,
    bool Secure,
    int LocalNatType,
    int RemoteNatType,
    int RelayType,
    uint NetState,
    string? RemoteWanIp,
    int RemoteWanPort);

internal sealed record TutkSessionInfoSnapshot(
    int Size,
    int Mode,
    int CorD,
    string? RemoteIp,
    int RemotePort,
    uint TxPacketCount,
    uint RxPacketCount,
    uint IotcVersion,
    int VendorId,
    int ProductId,
    int GroupId,
    int LocalNatType,
    int RemoteNatType,
    int RelayType,
    uint NetState,
    bool Secure,
    string? RemoteWanIp,
    int RemoteWanPort)
{
    public static TutkSessionInfoSnapshot FromWire(TutkSessionInfoWireData parsed) => new(
        parsed.Size,
        parsed.Mode,
        parsed.CorD,
        parsed.RemoteIp,
        parsed.RemotePort,
        parsed.TxPacketCount,
        parsed.RxPacketCount,
        parsed.IotcVersion,
        parsed.VendorId,
        parsed.ProductId,
        parsed.GroupId,
        parsed.LocalNatType,
        parsed.RemoteNatType,
        parsed.RelayType,
        parsed.NetState,
        parsed.Secure,
        parsed.RemoteWanIp,
        parsed.RemoteWanPort);

    public string RemoteEndpoint => string.IsNullOrWhiteSpace(RemoteIp)
        ? "unknown"
        : RemotePort > 0
            ? $"{RemoteIp}:{RemotePort}"
            : RemoteIp;

    public bool HasPrivateRemoteEndpoint => IsPrivateRemoteAddress(RemoteIp);

    public string ConnectionType => HasPrivateRemoteEndpoint
        ? "LAN (inferred)"
        : Mode switch
        {
            0 => "P2P direct",
            1 when RelayType == 2 => "TCP relay (SDK status)",
            1 when RelayType == 1 => "UDP relay (SDK status)",
            1 => "relay (SDK status)",
            2 => "LAN (SDK status)",
            _ => $"unknown(mode={Mode})"
        };

    private static bool IsPrivateRemoteAddress(string? value)
    {
        if (!IPAddress.TryParse(value, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal) return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xFE) == 0xFC; // Unique-local IPv6 (fc00::/7)

        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168) ||
               (bytes[0] == 169 && bytes[1] == 254);
    }

    public Dictionary<string, object?> ToDiagnosticFields() => new()
    {
        ["size"] = Size,
        ["mode"] = Mode,
        ["corD"] = CorD,
        ["remoteIp"] = RemoteIp,
        ["remotePort"] = RemotePort,
        ["txPacketCount"] = TxPacketCount,
        ["rxPacketCount"] = RxPacketCount,
        ["iotcVersion"] = IotcVersion,
        ["vendorId"] = VendorId,
        ["productId"] = ProductId,
        ["groupId"] = GroupId,
        ["localNatType"] = LocalNatType,
        ["remoteNatType"] = RemoteNatType,
        ["relayType"] = RelayType,
        ["netState"] = NetState,
        ["secure"] = Secure,
        ["remoteWanIp"] = RemoteWanIp,
        ["remoteWanPort"] = RemoteWanPort,
        ["connectionTypeEvidence"] = HasPrivateRemoteEndpoint
            ? "private_remote_ip"
            : "sdk_mode_and_relay_type",
        ["connectionType"] = ConnectionType
    };
}
