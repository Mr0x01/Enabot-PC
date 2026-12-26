using System.Buffers.Binary;

namespace Enabot.Tutk;

// Small video-only Annex-B -> MPEG-TS muxer. No decode/re-encode or external
// process is involved. PID 0=PAT, 0x1000=PMT, 0x100=video/PCR, program=1.
internal sealed class MpegTsVideoWriter
{
    private readonly Stream _output;
    private readonly int _codec;
    private readonly int[] _continuity = new int[8192];
    private readonly MemoryStream _prefix = new();
    private long _lastTables = -90000;
    public MpegTsVideoWriter(Stream output, int codec)
    {
        if (codec is not (78 or 80)) throw new NotSupportedException("Only H264/HEVC supported.");
        _output = output;
        _codec = codec;
    }
    public void AppendPrefix(byte[] parameter) => _prefix.Write(parameter);

    public void WriteFrame(ReadOnlySpan<byte> frame, long pts90k, bool keyFrame)
    {
        if (pts90k - _lastTables >= 9000 || keyFrame)
        {
            WriteSection(0, new byte[] { 0, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, 0xF0, 0 });
            WriteSection(0x1000, new byte[] { 2, 0xB0, 18, 0, 1, 0xC1, 0, 0,
                0xE1, 0, 0xF0, 0, (byte)(_codec == 78 ? 0x1B : 0x24), 0xE1, 0, 0xF0, 0 });
            _lastTables = pts90k;
        }
        using var pes = new MemoryStream();
        pes.Write(new byte[] { 0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5 });
        var pts = pts90k + 90000; // One-second decoding lead over PCR.
        pes.Write(new byte[] { (byte)(0x21 | ((pts >> 29) & 14)), (byte)(pts >> 22),
            (byte)(((pts >> 14) & 0xFE) | 1), (byte)(pts >> 7), (byte)(((pts << 1) & 0xFE) | 1) });
        // AUD gives demuxers an unambiguous access-unit boundary.
        pes.Write(_codec == 78 ? new byte[] { 0, 0, 0, 1, 9, 0xF0 }
            : new byte[] { 0, 0, 0, 1, 0x46, 1, 0x50 });
        _prefix.Position = 0;
        _prefix.CopyTo(pes);
        _prefix.SetLength(0);
        pes.Write(frame);
        WritePackets(0x100, pes.GetBuffer().AsSpan(0, checked((int)pes.Length)), pts90k, keyFrame);
    }

    private void WriteSection(int pid, byte[] section)
    {
        var payload = new byte[1 + section.Length + 4]; // pointer_field=0
        section.CopyTo(payload, 1);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1 + section.Length), Crc32(section));
        // PSI stuffing belongs to the payload, not another section.
        Span<byte> packet = stackalloc byte[188];
        packet.Fill(0xFF);
        Header(packet, pid, true, false);
        payload.CopyTo(packet[4..]);
        _output.Write(packet);
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= (uint)value << 24;
            for (var i = 0; i < 8; i++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    private void Header(Span<byte> packet, int pid, bool first, bool adaptation)
    {
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) | (first ? 0x40 : 0));
        packet[2] = (byte)pid;
        packet[3] = (byte)((adaptation ? 0x30 : 0x10) | (_continuity[pid]++ & 15));
    }

    private void WritePackets(int pid, ReadOnlySpan<byte> payload, long pcr90k, bool keyFrame)
    {
        var first = true;
        Span<byte> packet = stackalloc byte[188];
        while (!payload.IsEmpty)
        {
            packet.Fill(0xFF);
            var count = Math.Min(payload.Length, first ? 176 : 184);
            var adaptation = 184 - count;
            Header(packet, pid, first, adaptation > 0);
            if (adaptation > 0)
            {
                packet[4] = (byte)(adaptation - 1);
                if (adaptation > 1) packet[5] = (byte)(first ? 0x10 | (keyFrame ? 0x40 : 0) : 0);
                if (first)
                {
                    packet[6] = (byte)(pcr90k >> 25);
                    packet[7] = (byte)(pcr90k >> 17);
                    packet[8] = (byte)(pcr90k >> 9);
                    packet[9] = (byte)(pcr90k >> 1);
                    packet[10] = (byte)(((pcr90k & 1) << 7) | 0x7E);
                    packet[11] = 0;
                }
            }
            payload[..count].CopyTo(packet[(4 + adaptation)..]);
            _output.Write(packet);
            payload = payload[count..];
            first = false;
        }
    }
}
