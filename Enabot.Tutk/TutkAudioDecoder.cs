using System.Runtime.InteropServices;

namespace Enabot.Tutk;

internal sealed class TutkAudioDecoder : IDisposable
{
    private readonly string _directory;
    private FfmpegNativeApi? _ffmpeg;
    private nint _context, _packet, _frame;
    public TutkAudioDecoder(string directory) => _directory = directory;

    public List<byte[]> Decode(ReadOnlySpan<byte> data, (int Codec, int Rate, int Channels, int Bits) format)
    {
        if (format.Codec is 137 or 138)
            return new() { TutkAudioProtocol.DecodeG711(data, format.Codec == 138) };
        if (format.Codec == 140)
        {
            if (format.Bits == 16)
            {
                if (data.Length % (format.Channels * 2) != 0) throw new InvalidDataException("PCM Incomplete sample.");
                return new() { data.ToArray() };
            }
            var pcm = new byte[data.Length * 2];
            for (var i = 0; i < data.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)((data[i] - 128) << 8));
            return new() { pcm };
        }
        // Standard TUTK AAC, or a self-describing ADTS packet. Unknown raw
        // codecs must fail visibly rather than being interpreted as G711.
        var adts = data.Length > 7 && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0;
        if (format.Codec != 136 && !adts)
            throw new NotSupportedException($"Unsupported robot audio codec={format.Codec}, Keep audio_first_frame diagnostics.");
        EnsureAac();
        var encoded = adts ? data.ToArray() : AddAdts(data, format.Rate, format.Channels);
        var api = _ffmpeg!;
        api.PacketUnref(_packet);
        Check(api.NewPacket(_packet, encoded.Length));
        Marshal.Copy(encoded, 0, Marshal.ReadIntPtr(_packet, FfmpegNativeApi.PacketDataOffset), encoded.Length);
        Check(api.SendPacket(_context, _packet));
        var result = new List<byte[]>();
        while (true)
        {
            var received = api.ReceiveFrame(_context, _frame);
            if (received is FfmpegNativeApi.AvErrorAgain or FfmpegNativeApi.AvErrorEof) break;
            Check(received);
            try
            {
                var count = Marshal.ReadInt32(_frame, 112);
                var sampleFormat = Marshal.ReadInt32(_frame, 116);
                var rate = Marshal.ReadInt32(_frame, 208);
                if (rate != format.Rate) throw new InvalidDataException($"AAC Sample rate {rate} differs from device {format.Rate} . Stopping playback/recording.");
                var layout = (ulong)Marshal.ReadInt64(_frame, 216);
                if (layout != 0 && System.Numerics.BitOperations.PopCount(layout) != format.Channels)
                    throw new InvalidDataException("AAC Channel count mismatch.");
                var planes = Marshal.ReadIntPtr(_frame, 96);
                if (count <= 0 || count > 32768 || planes == 0) throw new InvalidDataException("AAC Unexpected decoder layout.");
                var pcm = new byte[checked(count * format.Channels * 2)];
                for (var i = 0; i < count; i++)
                    for (var channel = 0; channel < format.Channels; channel++)
                    {
                        var planar = sampleFormat is >= 5 and <= 9 or 11;
                        var kind = sampleFormat switch { >= 5 and <= 9 => sampleFormat - 5, 11 => 10, _ => sampleFormat };
                        var pointer = Marshal.ReadIntPtr(planes, (planar ? channel : 0) * IntPtr.Size);
                        var index = planar ? i : i * format.Channels + channel;
                        double value = kind switch
                        {
                            0 => (Marshal.ReadByte(pointer, index) - 128) / 128d,
                            1 => Marshal.ReadInt16(pointer, index * 2) / 32768d,
                            2 => Marshal.ReadInt32(pointer, index * 4) / 2147483648d,
                            3 => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(pointer, index * 4)),
                            4 => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(pointer, index * 8)),
                            10 => Marshal.ReadInt64(pointer, index * 8) / 9223372036854775808d,
                            _ => throw new NotSupportedException($"FFmpeg Audio sample_fmt={sampleFormat}.")
                        };
                        var sample = (short)Math.Clamp(Math.Round(value * 32768), short.MinValue, short.MaxValue);
                        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * format.Channels + channel) * 2), sample);
                    }
                result.Add(pcm);
            }
            finally { api.FrameUnref(_frame); }
        }
        return result;
    }

    private void EnsureAac()
    {
        if (_ffmpeg is not null) return;
        try
        {
            _ffmpeg = FfmpegNativeApi.Load(_directory);
            var codec = _ffmpeg.FindDecoder(86018); // AV_CODEC_ID_AAC
            if (codec == 0) throw new NotSupportedException("FFmpeg missing AAC decoder.");
            _context = _ffmpeg.AllocContext(codec);
            _packet = _ffmpeg.PacketAlloc(); _frame = _ffmpeg.FrameAlloc();
            if (_context == 0 || _packet == 0 || _frame == 0) throw new OutOfMemoryException("Cannot create audio decoder.");
            Check(_ffmpeg.Open2(_context, codec));
        }
        catch { Dispose(); throw; }
    }
    private void Check(int result)
    {
        if (result < 0) throw new InvalidDataException("FFmpeg Audio decoding failed: " + _ffmpeg!.ErrorString(result));
    }
    internal static byte[] AddAdts(ReadOnlySpan<byte> raw, int rate, int channels)
    {
        var rates = new[] { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
        var index = Array.IndexOf(rates, rate);
        if (index < 0 || channels is < 1 or > 2 || raw.Length > 8184) throw new InvalidDataException("AAC ADTS Invalid format.");
        var length = raw.Length + 7;
        var data = new byte[length];
        data[0] = 0xFF; data[1] = 0xF1;
        data[2] = (byte)(0x40 | (index << 2) | (channels >> 2));
        data[3] = (byte)(((channels & 3) << 6) | (length >> 11));
        data[4] = (byte)(length >> 3); data[5] = (byte)(((length & 7) << 5) | 31); data[6] = 0xFC;
        raw.CopyTo(data.AsSpan(7));
        return data;
    }
    public void Dispose()
    {
        if (_ffmpeg is null) return;
        if (_frame != 0) _ffmpeg.FrameFree(ref _frame);
        if (_packet != 0) _ffmpeg.PacketFree(ref _packet);
        if (_context != 0) _ffmpeg.FreeContext(ref _context);
        _ffmpeg.Dispose(); _ffmpeg = null;
    }
}
