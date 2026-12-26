using System.Buffers.Binary;

namespace Enabot.Tutk;

internal sealed record TutkAudioFrame(byte[] Pcm, int SampleRate, int Channels,
    long ReceivedTimestamp, int SessionGeneration);
internal sealed record CaptureAudioFormat(int SampleRate, int Channels);

internal static class TutkAudioProtocol
{
    public static void Deliver(TutkAudioFrame frame, bool monitor,
        Action<TutkAudioFrame> record, Action<TutkAudioFrame> playback)
    {
        record(frame);
        if (monitor) playback(frame);
    }
    public static (int Codec, int Rate, int Channels, int Bits) Parse(ReadOnlySpan<byte> info)
    {
        if (info.Length < 16) throw new InvalidDataException("Audio frame metadata shorter than 16 bytes.");
        var rates = new[] { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 };
        var index = info[2] >> 2;
        if (index >= rates.Length) throw new NotSupportedException($"unknown TUTK Sample rate flag {info[2]}.");
        return (BinaryPrimitives.ReadUInt16LittleEndian(info), rates[index], (info[2] & 1) + 1,
            (info[2] & 2) != 0 ? 16 : 8);
    }

    public static byte[] TalkFrameInfo(uint timestampMs)
    {
        var info = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(info, 138); // G711 A-law
        // APK uses flags=14 (16k/16bit/mono) despite capturing at 8k.
        // Keep that wire convention; microphone PCM itself is 8k/mono/16bit.
        info[2] = 14;
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(12), timestampMs);
        return info;
    }

    public static byte[] SpeakerControl(bool existingChannel)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 2);
        bytes[4] = existingChannel ? (byte)1 : (byte)0;
        return bytes;
    }

    public static byte[] DecodeG711(ReadOnlySpan<byte> encoded, bool aLaw)
    {
        var pcm = new byte[checked(encoded.Length * 2)];
        for (var i = 0; i < encoded.Length; i++)
        {
            int sample;
            if (aLaw)
            {
                var value = encoded[i] ^ 0x55;
                sample = (value & 15) << 4;
                var exponent = (value & 0x70) >> 4;
                sample += exponent == 0 ? 8 : 0x108;
                if (exponent > 1) sample <<= exponent - 1;
                if ((value & 0x80) == 0) sample = -sample;
            }
            else
            {
                var value = (~encoded[i]) & 255;
                sample = (((value & 15) << 3) + 0x84) << ((value >> 4) & 7);
                sample = (value & 0x80) != 0 ? 0x84 - sample : sample - 0x84;
            }
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)sample);
        }
        return pcm;
    }

    public static byte[] EncodeALaw(ReadOnlySpan<byte> pcm)
    {
        if ((pcm.Length & 1) != 0) throw new ArgumentException("PCM samples must contain complete 16 bit data.");
        var encoded = new byte[pcm.Length / 2];
        for (var i = 0; i < encoded.Length; i++)
        {
            var sample = (int)BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]);
            var mask = sample >= 0 ? 0xD5 : 0x55;
            if (sample < 0) sample = -sample - 1;
            var segment = 0;
            for (var limit = 255; segment < 8 && sample > limit; limit = (limit << 1) | 1) segment++;
            var value = segment >= 8 ? 0x7F : (segment << 4) | ((sample >> (segment < 2 ? 4 : segment + 3)) & 15);
            encoded[i] = (byte)(value ^ mask);
        }
        return encoded;
    }
}
