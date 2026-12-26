using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Enabot.Tutk;

internal static class WaveApi
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct Format
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
        public Format(int rate, int channels)
        {
            Tag = 1; Channels = (ushort)channels; Rate = (uint)rate;
            BlockAlign = (ushort)(channels * 2); BytesPerSecond = Rate * BlockAlign; Bits = 16; Extra = 0;
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Header
    {
        public nint Data;
        public uint Length, Recorded;
        public nuint User;
        public uint Flags, Loops;
        public nint Next;
        public nuint Reserved;
    }
    internal static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();
    [DllImport("winmm.dll")] internal static extern uint waveInOpen(out nint handle, uint id, ref Format format, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] internal static extern uint waveInPrepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInUnprepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInAddBuffer(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInStart(nint handle);
    [DllImport("winmm.dll")] internal static extern uint waveInReset(nint handle);
    [DllImport("winmm.dll")] internal static extern uint waveInClose(nint handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutOpen(out nint handle, uint id, ref Format format, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] internal static extern uint waveOutPrepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutUnprepareHeader(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutWrite(nint handle, nint header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutReset(nint handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutClose(nint handle);
    internal static void Check(uint result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"{operation} failed: WinMM={result}.Check the default audio device and Windows microphone permissions.");
    }

    internal sealed class Buffer
    {
        public nint Pointer { get; }
        public nint Data { get; }
        public bool Prepared;
        private int _freed;
        public Buffer(int size)
        {
            Data = Marshal.AllocHGlobal(size);
            Pointer = Marshal.AllocHGlobal((int)HeaderSize);
            Marshal.StructureToPtr(new Header { Data = Data, Length = (uint)size }, Pointer, false);
        }
        public Header Read() => Marshal.PtrToStructure<Header>(Pointer);
        public void Free()
        {
            if (Interlocked.Exchange(ref _freed, 1) != 0) return;
            Prepared = false;
            Marshal.FreeHGlobal(Pointer); Marshal.FreeHGlobal(Data);
        }
    }
}

internal sealed class WindowsMicrophone : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    public WindowsMicrophone(Action<byte[]> received, Action<Exception> failed)
    {
        // Device opening is explicit, only after the user enabled talk.
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _worker = Task.Run(() => Run(received, failed, ready));
        try { ready.Task.GetAwaiter().GetResult(); }
        catch { _stop.Cancel(); _worker.GetAwaiter().GetResult(); _stop.Dispose(); throw; }
    }
    private void Run(Action<byte[]> received, Action<Exception> failed, TaskCompletionSource<bool> ready)
    {
        nint handle = 0;
        var buffers = new List<WaveApi.Buffer>();
        try
        {
            var format = new WaveApi.Format(8000, 1);
            WaveApi.Check(WaveApi.waveInOpen(out handle, uint.MaxValue, ref format, 0, 0, 0), "waveInOpen");
            for (var i = 0; i < 6; i++)
            {
                var buffer = new WaveApi.Buffer(320); // 20ms, 8k, mono, S16
                buffers.Add(buffer);
                WaveApi.Check(WaveApi.waveInPrepareHeader(handle, buffer.Pointer, WaveApi.HeaderSize), "waveInPrepareHeader");
                buffer.Prepared = true;
                WaveApi.Check(WaveApi.waveInAddBuffer(handle, buffer.Pointer, WaveApi.HeaderSize), "waveInAddBuffer");
            }
            WaveApi.Check(WaveApi.waveInStart(handle), "waveInStart");
            ready.TrySetResult(true);
            while (!_stop.IsCancellationRequested)
            {
                foreach (var buffer in buffers)
                {
                    var header = buffer.Read();
                    if ((header.Flags & 1) == 0) continue;
                    if (header.Recorded > 0 && !_stop.IsCancellationRequested)
                    {
                        var pcm = new byte[header.Recorded & ~1u];
                        Marshal.Copy(buffer.Data, pcm, 0, pcm.Length);
                        received(pcm);
                    }
                    if (!_stop.IsCancellationRequested)
                        WaveApi.Check(WaveApi.waveInAddBuffer(handle, buffer.Pointer, WaveApi.HeaderSize), "waveInAddBuffer");
                }
                _stop.Token.WaitHandle.WaitOne(5);
            }
        }
        catch (Exception ex)
        {
            if (!ready.TrySetException(ex) && !_stop.IsCancellationRequested) failed(ex);
        }
        finally
        {
            if (handle != 0) WaveApi.waveInReset(handle);
            foreach (var buffer in buffers)
            {
                // Never free a buffer the driver still owns.
                if (!buffer.Prepared || WaveApi.waveInUnprepareHeader(handle, buffer.Pointer, WaveApi.HeaderSize) == 0) buffer.Free();
            }
            if (handle != 0) WaveApi.waveInClose(handle);
        }
    }
    public void Dispose()
    {
        _stop.Cancel();
        _worker.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}

internal sealed class WindowsAudioPlayback : IDisposable
{
    private readonly Channel<TutkAudioFrame> _queue = Channel.CreateBounded<TutkAudioFrame>(new BoundedChannelOptions(12)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private int _enabled, _epoch;
    public bool Enabled => Volatile.Read(ref _enabled) != 0;
    public event Action<Exception>? Failed;
    public WindowsAudioPlayback() => _worker = Task.Run(Run);
    public void SetEnabled(bool value)
    {
        Volatile.Write(ref _enabled, value ? 1 : 0);
        Interlocked.Increment(ref _epoch);
    }
    public void Submit(TutkAudioFrame frame)
    {
        if (Enabled) _queue.Writer.TryWrite(frame);
    }
    private void Run()
    {
        nint handle = 0;
        var buffers = new List<WaveApi.Buffer>();
        var rate = 0; var channels = 0; var epoch = -1;
        void Close()
        {
            if (handle != 0) WaveApi.waveOutReset(handle);
            foreach (var buffer in buffers)
                if (!buffer.Prepared || WaveApi.waveOutUnprepareHeader(handle, buffer.Pointer, WaveApi.HeaderSize) == 0) buffer.Free();
            buffers.Clear();
            if (handle != 0) WaveApi.waveOutClose(handle);
            handle = 0;
        }
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    if (epoch != Volatile.Read(ref _epoch))
                    {
                        Close();
                        while (_queue.Reader.TryRead(out _)) { }
                        epoch = Volatile.Read(ref _epoch);
                    }
                    buffers.RemoveAll(buffer =>
                    {
                        if ((buffer.Read().Flags & 1) == 0) return false;
                        WaveApi.Check(WaveApi.waveOutUnprepareHeader(handle, buffer.Pointer, WaveApi.HeaderSize), "waveOutUnprepareHeader");
                        buffer.Free();
                        return true;
                    });
                    if (!Enabled || buffers.Count >= 6 || !_queue.Reader.TryRead(out var frame))
                    { _stop.Token.WaitHandle.WaitOne(5); continue; }
                    if (handle == 0 || rate != frame.SampleRate || channels != frame.Channels)
                    {
                        Close();
                        var format = new WaveApi.Format(frame.SampleRate, frame.Channels);
                        WaveApi.Check(WaveApi.waveOutOpen(out handle, uint.MaxValue, ref format, 0, 0, 0), "waveOutOpen");
                        rate = frame.SampleRate; channels = frame.Channels;
                    }
                    var buffer = new WaveApi.Buffer(frame.Pcm.Length);
                    buffers.Add(buffer);
                    Marshal.Copy(frame.Pcm, 0, buffer.Data, frame.Pcm.Length);
                    WaveApi.Check(WaveApi.waveOutPrepareHeader(handle, buffer.Pointer, WaveApi.HeaderSize), "waveOutPrepareHeader");
                    buffer.Prepared = true;
                    WaveApi.Check(WaveApi.waveOutWrite(handle, buffer.Pointer, WaveApi.HeaderSize), "waveOutWrite");
                }
                catch (Exception ex)
                {
                    SetEnabled(false); Close(); Failed?.Invoke(ex);
                }
            }
        }
        finally { Close(); }
    }

    public void Dispose()
    {
        _stop.Cancel(); _queue.Writer.TryComplete(); _worker.GetAwaiter().GetResult(); _stop.Dispose();
    }
}
