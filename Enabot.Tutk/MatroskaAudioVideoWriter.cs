using System.Buffers.Binary;
using System.Text;

namespace Enabot.Tutk;

internal sealed class MatroskaAudioVideoWriter
{
    private readonly Stream _stream;
    private readonly int _codec;
    private readonly long _segmentStart, _durationOffset;
    private readonly List<(long Time, long Position)> _cues = new();
    private long _durationMs;
    private bool _finished;

    public MatroskaAudioVideoWriter(Stream stream, int codec, int width, int height,
        CaptureAudioFormat audio, byte[][] parameters)
    {
        if (width <= 0 || height <= 0 || audio.SampleRate <= 0 || audio.Channels is < 1 or > 2)
            throw new InvalidDataException("Incomplete recording track parameters.");
        _stream = stream; _codec = codec;
        Write(0x1A45DFA3, Join(UInt(0x4286, 1), UInt(0x42F7, 1), UInt(0x42F2, 4), UInt(0x42F3, 8),
            Text(0x4282, "matroska"), UInt(0x4287, 4), UInt(0x4285, 2)));
        _stream.Write(new byte[] { 0x18, 0x53, 0x80, 0x67, 1, 255, 255, 255, 255, 255, 255, 255 });
        _segmentStart = _stream.Position;
        Write(0x1549A966, Join(UInt(0x2AD7B1, 1_000_000), Text(0x4D80, "Enabot-PC"), Text(0x5741, "Enabot-PC"),
            Element(0x4489, Float(0))));
        _durationOffset = _stream.Position - 8;
        var video = Element(0xAE, Join(UInt(0xD7, 1), UInt(0x73C5, 1), UInt(0x83, 1), UInt(0x9C, 0),
            Text(0x86, codec == 78 ? "V_MPEG4/ISO/AVC" : "V_MPEGH/ISO/HEVC"),
            Element(0x63A2, CodecPrivate(codec, parameters)),
            Element(0xE0, Join(UInt(0xB0, width), UInt(0xBA, height)))));
        var sound = Element(0xAE, Join(UInt(0xD7, 2), UInt(0x73C5, 2), UInt(0x83, 2), UInt(0x9C, 0),
            Text(0x86, "A_PCM/INT/LIT"),
            Element(0xE1, Join(Element(0xB5, Float(audio.SampleRate)), UInt(0x9F, audio.Channels), UInt(0x6264, 16)))));
        Write(0x1654AE6B, Join(video, sound));
    }

    public void WriteVideo(ReadOnlySpan<byte> annexB, long milliseconds, bool keyFrame)
    {
        var bytes = annexB.ToArray();
        using var payload = new MemoryStream();
        Span<byte> size = stackalloc byte[4];
        foreach (var unit in SourceVideoCapture.AnnexBUnits(bytes, bytes.Length, _codec))
        {
            var data = bytes.AsSpan(unit.Offset, unit.Count);
            var prefix = data[2] == 1 ? 3 : 4;
            var nal = data[prefix..];
            BinaryPrimitives.WriteInt32BigEndian(size, nal.Length);
            payload.Write(size); payload.Write(nal);
        }
        if (payload.Length == 0) throw new InvalidDataException("Video frame is not Annex-B format.");
        WriteBlock(1, payload.GetBuffer().AsSpan(0, (int)payload.Length), milliseconds, keyFrame, 0);
    }

    public void WriteAudio(ReadOnlySpan<byte> pcm, long milliseconds, int rate, int channels) =>
        WriteBlock(2, pcm, milliseconds, true, (long)Math.Ceiling(pcm.Length * 1000d / (rate * channels * 2)));

    private void WriteBlock(int track, ReadOnlySpan<byte> bytes, long milliseconds, bool key, long duration)
    {
        if (_finished) throw new InvalidOperationException("Recording finished.");
        milliseconds = Math.Max(0, milliseconds);
        var position = _stream.Position - _segmentStart;
        var block = new byte[4 + bytes.Length];
        block[0] = (byte)(0x80 | track); block[3] = key ? (byte)0x80 : (byte)0;
        bytes.CopyTo(block.AsSpan(4));
        Write(0x1F43B675, Join(UInt(0xE7, milliseconds), Element(0xA3, block)));
        if (track == 1 && key) _cues.Add((milliseconds, position));
        _durationMs = Math.Max(_durationMs, milliseconds + duration);
    }

    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        if (_cues.Count > 0)
            Write(0x1C53BB6B, Join(_cues.Select(c => Element(0xBB, Join(UInt(0xB3, c.Time),
                Element(0xB7, Join(UInt(0xF7, 1), UInt(0xF1, c.Position)))))).ToArray()));
        var end = _stream.Position;
        _stream.Position = _durationOffset; _stream.Write(Float(_durationMs)); _stream.Position = end;
    }

    internal static byte[] CodecPrivate(int codec, byte[][] parameters)
    {
        var nals = parameters.Select(p => p.AsSpan(p[2] == 1 ? 3 : 4).ToArray()).ToArray();
        if (codec == 78)
        {
            var sps = nals.First(n => (n[0] & 31) == 7);
            var pps = nals.First(n => (n[0] & 31) == 8);
            if (sps.Length < 4) throw new InvalidDataException("AVC SPS incomplete.");
            return Join(new byte[] { 1, sps[1], sps[2], sps[3], 255, 0xE1 }, Nal16(sps), new byte[] { 1 }, Nal16(pps));
        }
        var hevcSps = nals.First(n => ((n[0] >> 1) & 63) == 33);
        var rbsp = new List<byte>();
        for (var i = 2; i < hevcSps.Length; i++)
        {
            if (i >= 4 && hevcSps[i] == 3 && hevcSps[i - 1] == 0 && hevcSps[i - 2] == 0) continue;
            rbsp.Add(hevcSps[i]);
        }
        if (rbsp.Count < 13) throw new InvalidDataException("HEVC SPS incomplete.");
        var config = new byte[23]; config[0] = 1;
        rbsp.Skip(1).Take(12).ToArray().CopyTo(config, 1);
        config[13] = 0xF0; config[15] = 0xFC; config[16] = 0xFD;
        config[17] = 0xF8; config[18] = 0xF8;
        config[21] = (byte)(((((rbsp[0] >> 1) & 7) + 1) << 3) | ((rbsp[0] & 1) << 2) | 3);
        config[22] = 3;
        using var result = new MemoryStream(); result.Write(config);
        foreach (var type in new[] { 32, 33, 34 })
        {
            var nal = nals.First(n => ((n[0] >> 1) & 63) == type);
            result.Write(new byte[] { (byte)(0x80 | type), 0, 1 }); result.Write(Nal16(nal));
        }
        return result.ToArray();
    }

    private static byte[] Nal16(byte[] bytes)
    {
        if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("Video parameters too long.");
        return Join(new byte[] { (byte)(bytes.Length >> 8), (byte)bytes.Length }, bytes);
    }
    private void Write(uint id, byte[] bytes) => _stream.Write(Element(id, bytes));
    private static byte[] Text(uint id, string text) => Element(id, Encoding.UTF8.GetBytes(text));
    private static byte[] Float(double value)
    {
        var bytes = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes, BitConverter.DoubleToInt64Bits(value)); return bytes;
    }
    private static byte[] UInt(uint id, long value)
    {
        var bytes = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        var offset = 0; while (offset < 7 && bytes[offset] == 0) offset++;
        return Element(id, bytes[offset..]);
    }
    private static byte[] Element(uint id, byte[] bytes)
    {
        Span<byte> header = stackalloc byte[12];
        var idLength = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 255 ? 2 : 1;
        for (var i = 0; i < idLength; i++) header[i] = (byte)(id >> (8 * (idLength - i - 1)));
        var length = 1; while ((ulong)bytes.Length >= (1UL << (7 * length)) - 1) length++;
        var size = (ulong)(uint)bytes.Length | (1UL << (7 * length));
        for (var i = 0; i < length; i++) header[idLength + i] = (byte)(size >> (8 * (length - i - 1)));
        return Join(header[..(idLength + length)].ToArray(), bytes);
    }
    private static byte[] Join(params byte[][] arrays)
    {
        var bytes = new byte[arrays.Sum(a => a.Length)]; var offset = 0;
        foreach (var array in arrays) { array.CopyTo(bytes, offset); offset += array.Length; }
        return bytes;
    }
}
