using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Enabot.Tutk;

internal sealed class DecodedVideoFrame : IDisposable
{
    private readonly DecodedVideoBufferPool _pool;
    private byte[]? _buffer;

    public DecodedVideoFrame(
        DecodedVideoBufferPool pool,
        byte[] buffer,
        int width,
        int height,
        int stride,
        int codecId,
        bool isKeyFrame,
        uint frameNumber,
        long pts100ns,
        long receivedTimestamp,
        int sessionGeneration = 0)
    {
        _pool = pool;
        _buffer = buffer;
        Width = width;
        Height = height;
        Stride = stride;
        CodecId = codecId;
        IsKeyFrame = isKeyFrame;
        FrameNumber = frameNumber;
        Pts100ns = pts100ns;
        ReceivedTimestamp = receivedTimestamp;
        SessionGeneration = sessionGeneration;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int CodecId { get; }
    public bool IsKeyFrame { get; }
    public uint FrameNumber { get; }
    public long Pts100ns { get; }
    public long ReceivedTimestamp { get; }
    public int SessionGeneration { get; }
    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(DecodedVideoFrame));

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
            _pool.Return(buffer);
    }
}

internal sealed class DecodedVideoBufferPool
{
    private const int MaxRetainedBuffers = 8;
    private const int MaxRetainedBufferBytes = 64 * 1024 * 1024;
    private readonly ConcurrentBag<byte[]> _buffers = new();
    private int _count;

    public byte[] Rent(int minimumLength)
    {
        while (_buffers.TryTake(out var buffer))
        {
            Interlocked.Decrement(ref _count);
            if (buffer.Length >= minimumLength)
                return buffer;
        }
        return new byte[minimumLength];
    }

    public void Return(byte[] buffer)
    {
        if (buffer.Length > MaxRetainedBufferBytes)
            return;
        if (Interlocked.Increment(ref _count) <= MaxRetainedBuffers)
        {
            _buffers.Add(buffer);
            return;
        }
        Interlocked.Decrement(ref _count);
    }
}

internal sealed class SpscEncodedFrameQueue
{
    private readonly object _gate = new();
    private readonly Queue<TutkVideoFrame> _queue = new();
    private readonly int _capacity;
    private readonly long _maximumBytes;
    private long _bytes;
    private bool _completed;

    public SpscEncodedFrameQueue(int capacity, long maximumBytes)
    {
        _capacity = capacity;
        _maximumBytes = maximumBytes;
    }

    public bool TryEnqueue(TutkVideoFrame frame)
    {
        lock (_gate)
        {
            if (_completed || _queue.Count >= _capacity ||
                _bytes + frame.ValidLength > _maximumBytes)
                return false;
            _queue.Enqueue(frame);
            _bytes += frame.ValidLength;
            Monitor.Pulse(_gate);
            return true;
        }
    }

    public bool WaitDequeue(
        CancellationToken cancellationToken,
        out TutkVideoFrame? frame)
    {
        lock (_gate)
        {
            while (_queue.Count == 0 && !_completed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Monitor.Wait(_gate, 100);
            }
            if (_queue.Count == 0)
            {
                frame = null;
                return false;
            }
            frame = _queue.Dequeue();
            _bytes -= frame.ValidLength;
            return true;
        }
    }

    public int Clear()
    {
        lock (_gate)
        {
            var count = _queue.Count;
            _queue.Clear();
            _bytes = 0;
            return count;
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.PulseAll(_gate);
        }
    }

    public EncodedQueueSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var oldest = _queue.Count == 0
                ? 0
                : Stopwatch.GetElapsedTime(_queue.Peek().ReceivedTimestamp).TotalMilliseconds;
            return new EncodedQueueSnapshot(_queue.Count, _bytes, oldest);
        }
    }
}

internal sealed record EncodedQueueSnapshot(int Depth, long Bytes, double OldestAgeMs);

internal sealed class DecodedVideoFrameQueue
{
    private readonly object _gate = new();
    private readonly Queue<DecodedVideoFrame> _queue = new();
    private readonly int _capacity;

    public DecodedVideoFrameQueue(int capacity)
    {
        _capacity = capacity;
    }

    public bool TryEnqueue(DecodedVideoFrame frame, out bool droppedOldest)
    {
        DecodedVideoFrame? discarded = null;
        lock (_gate)
        {
            droppedOldest = false;
            if (_queue.Count >= _capacity)
            {
                discarded = _queue.Dequeue();
                droppedOldest = true;
            }
            _queue.Enqueue(frame);
        }
        discarded?.Dispose();
        return true;
    }

    public bool TryDequeueDue(long targetPts100ns, out DecodedVideoFrame? frame)
    {
        lock (_gate)
        {
            if (_queue.Count == 0 || _queue.Peek().Pts100ns > targetPts100ns)
            {
                frame = null;
                return false;
            }
            frame = _queue.Dequeue();
            return true;
        }
    }

    public int Clear()
    {
        DecodedVideoFrame[] discarded;
        lock (_gate)
        {
            discarded = _queue.ToArray();
            _queue.Clear();
        }
        foreach (var frame in discarded)
            frame.Dispose();
        return discarded.Length;
    }

    public DecodedQueueSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            if (_queue.Count == 0)
                return new DecodedQueueSnapshot(0, 0, 0);
            return new DecodedQueueSnapshot(
                _queue.Count,
                _queue.Peek().Pts100ns,
                _queue.Last().Pts100ns);
        }
    }
}

internal sealed record DecodedQueueSnapshot(
    int Depth,
    long OldestPts100ns,
    long NewestPts100ns)
{
    public double DurationMs => Depth <= 1
        ? 0
        : Math.Max(0, (NewestPts100ns - OldestPts100ns) / 10_000d);
}

internal sealed class TimingSamples
{
    private readonly object _gate = new();
    private readonly double[] _values;
    private int _count;
    private int _next;

    public TimingSamples(int capacity = 256)
    {
        _values = new double[capacity];
    }

    public void Add(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
            return;
        lock (_gate)
        {
            _values[_next] = value;
            _next = (_next + 1) % _values.Length;
            _count = Math.Min(_count + 1, _values.Length);
        }
    }

    public (double P50, double P95) SnapshotAndReset()
    {
        lock (_gate)
        {
            if (_count == 0)
                return (0, 0);
            var copy = new double[_count];
            Array.Copy(_values, copy, _count);
            Array.Sort(copy);
            var p50 = copy[(int)Math.Clamp(Math.Ceiling(copy.Length * 0.50) - 1, 0, copy.Length - 1)];
            var p95 = copy[(int)Math.Clamp(Math.Ceiling(copy.Length * 0.95) - 1, 0, copy.Length - 1)];
            _count = 0;
            _next = 0;
            return (p50, p95);
        }
    }
}

internal sealed record TutkNativeVideoDiagnostics(
    double DecodedFps,
    double PresentedFps,
    int EncodedQueueDepth,
    long EncodedQueueBytes,
    double EncodedQueueMaxAgeMs,
    int DecodedQueueDepth,
    double DecodedQueueDurationMs,
    double PresentationLatencyMs,
    long FrameNumberGaps,
    long DecoderErrors,
    long DecoderResets,
    long DroppedEncodedFrames,
    long DroppedDecodedFrames,
    long DecodedQueueOverflowDrops,
    long DueFrameCoalescedDrops,
    long RecoveryFrameDrops,
    long SchedulerRecoveries,
    string SchedulerState,
    double SchedulerTickP50Ms,
    double SchedulerTickP95Ms,
    long TargetPts100ns,
    long OldestPts100ns,
    long NewestPts100ns,
    double SchedulerPhaseErrorMs,
    double SchedulerBufferSpanMs,
    double MsSinceLastHandoff,
    string? LastSchedulerRecoveryReason,
    double LastSchedulerRecoveryMagnitudeMs,
    string PtsSource,
    double DecodeP50Ms,
    double DecodeP95Ms,
    double ConversionP50Ms,
    double ConversionP95Ms,
    double PresentP50Ms,
    double PresentP95Ms,
    long AllocatedBytes,
    int GcCollections,
    int? CodecId,
    string DecoderBackend,
    string RendererBackend);

internal sealed record TutkVideoPipelineSnapshot(
    long DecodedFrames,
    long DisplayedFrames,
    int ReceiveQueueDepth,
    int DecodeQueueDepth,
    double? LastFrameAgeMs);

internal sealed class FfmpegVideoDecoder : IDisposable
{
    private readonly FfmpegNativeApi _ffmpeg;
    private readonly DecodedVideoBufferPool _bufferPool;
    private readonly TimingSamples _conversionSamples;
    private readonly nint _sourceData;
    private readonly nint _sourceStride;
    private readonly nint _destinationData;
    private readonly nint _destinationStride;
    private nint _codecContext;
    private nint _packet;
    private nint _frame;
    private nint _swsContext;
    private int _swsWidth;
    private int _swsHeight;
    private int _swsFormat;
    private bool _disposed;

    private FfmpegVideoDecoder(
        FfmpegNativeApi ffmpeg,
        int codecId,
        DecodedVideoBufferPool bufferPool,
        TimingSamples conversionSamples)
    {
        _ffmpeg = ffmpeg;
        _bufferPool = bufferPool;
        _conversionSamples = conversionSamples;
        _sourceData = Marshal.AllocHGlobal(IntPtr.Size * 8);
        _sourceStride = Marshal.AllocHGlobal(sizeof(int) * 8);
        _destinationData = Marshal.AllocHGlobal(IntPtr.Size * 8);
        _destinationStride = Marshal.AllocHGlobal(sizeof(int) * 8);

        try
        {
            var ffmpegCodecId = codecId switch
            {
                78 => FfmpegNativeApi.CodecIdH264,
                80 => FfmpegNativeApi.CodecIdHevc,
                _ => throw new NotSupportedException($"Unsupported TUTK codec id: {codecId}. ")
            };
            var codec = _ffmpeg.FindDecoder(ffmpegCodecId);
            if (codec == 0)
                throw new InvalidOperationException($"FFmpeg Missing codec id={ffmpegCodecId}. ");

            _codecContext = _ffmpeg.AllocContext(codec);
            if (_codecContext == 0)
                throw new InvalidOperationException("FFmpeg avcodec_alloc_context3 failed. ");
            var openResult = _ffmpeg.Open2(_codecContext, codec);
            if (openResult < 0)
                throw new InvalidOperationException(
                    $"FFmpeg avcodec_open2 failed: {openResult} {_ffmpeg.ErrorString(openResult)}. ");

            _packet = _ffmpeg.PacketAlloc();
            _frame = _ffmpeg.FrameAlloc();
            if (_packet == 0 || _frame == 0)
                throw new InvalidOperationException("FFmpeg packet/frame allocation failed. ");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static FfmpegVideoDecoder CreateForCodec(
        string? configuredDirectory,
        int codecId,
        DecodedVideoBufferPool bufferPool,
        TimingSamples conversionSamples)
    {
        var ffmpeg = FfmpegNativeApi.Load(configuredDirectory);
        try
        {
            return new FfmpegVideoDecoder(
                ffmpeg, codecId, bufferPool, conversionSamples);
        }
        catch
        {
            ffmpeg.Dispose();
            throw;
        }
    }

    public string VersionSummary => _ffmpeg.VersionSummary;

    public void Decode(
        TutkVideoFrame encoded,
        Action<DecodedVideoFrame> onFrame)
    {
        ThrowIfDisposed();
        var length = Math.Clamp(encoded.ValidLength, 0, encoded.Data.Length);
        if (length == 0)
            return;

        _ffmpeg.PacketUnref(_packet);
        var newPacketResult = _ffmpeg.NewPacket(_packet, length);
        if (newPacketResult < 0)
            throw new InvalidOperationException(
                $"FFmpeg av_new_packet failed: {newPacketResult} {_ffmpeg.ErrorString(newPacketResult)}. ");

        try
        {
            var packetData = Marshal.ReadIntPtr(
                _packet, FfmpegNativeApi.PacketDataOffset);
            var packetSize = Marshal.ReadInt32(
                _packet, FfmpegNativeApi.PacketSizeOffset);
            if (packetData == 0 || packetSize != length)
                throw new InvalidOperationException(
                    $"FFmpeg AVPacket invalid layout: data={(packetData == 0 ? "null" : "nonempty")}, " +
                    $"size={packetSize}, expected={length}. ");
            Marshal.Copy(encoded.Data, 0, packetData, length);
            var pts90k = (long)Math.Round(encoded.Pts100ns * 90_000d / 10_000_000d);
            Marshal.WriteInt64(_packet, FfmpegNativeApi.PacketPtsOffset, pts90k);
            Marshal.WriteInt64(_packet, FfmpegNativeApi.PacketDtsOffset, pts90k);
            Marshal.WriteInt32(
                _packet,
                FfmpegNativeApi.PacketFlagsOffset,
                encoded.IsKeyFrame ? FfmpegNativeApi.AvPacketFlagKey : 0);

            var sendResult = _ffmpeg.SendPacket(_codecContext, _packet);
            if (sendResult < 0)
            {
                if (sendResult == FfmpegNativeApi.AvErrorAgain)
                    throw new InvalidOperationException("FFmpeg decoder input queue full. ");
                throw new InvalidOperationException(
                    $"FFmpeg avcodec_send_packet failed: {sendResult} {_ffmpeg.ErrorString(sendResult)}. ");
            }

            var outputIndex = 0;
            while (true)
            {
                var receiveResult = _ffmpeg.ReceiveFrame(_codecContext, _frame);
                if (receiveResult == FfmpegNativeApi.AvErrorAgain ||
                    receiveResult == FfmpegNativeApi.AvErrorEof)
                    break;
                if (receiveResult < 0)
                    throw new InvalidOperationException(
                        $"FFmpeg avcodec_receive_frame failed: {receiveResult} {_ffmpeg.ErrorString(receiveResult)}. ");

                try
                {
                    var width = FfmpegNativeApi.ReadFrameWidth(_frame);
                    var height = FfmpegNativeApi.ReadFrameHeight(_frame);
                    var format = FfmpegNativeApi.ReadFrameFormat(_frame);
                    if (width <= 0 || height <= 0 || format < 0)
                        throw new InvalidOperationException(
                            $"FFmpeg Invalid output frame: {width}x{height}, format={format}. ");

                    EnsureConverter(width, height, format);
                    var stride = checked(width * 4);
                    byte[]? rented = _bufferPool.Rent(checked(stride * height));
                    try
                    {
                        for (var plane = 0; plane < 8; plane++)
                        {
                            Marshal.WriteIntPtr(
                                _sourceData,
                                plane * IntPtr.Size,
                                FfmpegNativeApi.ReadFrameData(_frame, plane));
                            Marshal.WriteInt32(
                                _sourceStride,
                                plane * sizeof(int),
                                FfmpegNativeApi.ReadFrameLineSize(_frame, plane));
                        }

                        var pinned = GCHandle.Alloc(rented, GCHandleType.Pinned);
                        try
                        {
                            Marshal.WriteIntPtr(_destinationData, pinned.AddrOfPinnedObject());
                            Marshal.WriteInt32(_destinationStride, stride);
                            var conversionStart = Stopwatch.GetTimestamp();
                            var scaled = _ffmpeg.SwsScale(
                                _swsContext,
                                _sourceData,
                                _sourceStride,
                                0,
                                height,
                                _destinationData,
                                _destinationStride);
                            _conversionSamples.Add(
                                Stopwatch.GetElapsedTime(conversionStart).TotalMilliseconds);
                            if (scaled < 0)
                                throw new InvalidOperationException(
                                    $"FFmpeg sws_scale failed: {scaled} {_ffmpeg.ErrorString(scaled)}. ");
                        }
                        finally
                        {
                            pinned.Free();
                        }

                        var decoded = new DecodedVideoFrame(
                            _bufferPool,
                            rented,
                            width,
                            height,
                            stride,
                            encoded.CodecId,
                            encoded.IsKeyFrame,
                            unchecked(encoded.FrameNumber + (uint)outputIndex),
                            encoded.Pts100ns + (long)Math.Round(
                                outputIndex * (10_000_000d / 30d)),
                            encoded.ReceivedTimestamp,
                            encoded.SessionGeneration);
                        rented = null;
                        try
                        {
                            onFrame(decoded);
                        }
                        catch
                        {
                            decoded.Dispose();
                            throw;
                        }
                        outputIndex++;
                    }
                    finally
                    {
                        if (rented is not null)
                            _bufferPool.Return(rented);
                    }
                }
                finally
                {
                    _ffmpeg.FrameUnref(_frame);
                }
            }
        }
        finally
        {
            _ffmpeg.PacketUnref(_packet);
        }
    }

    public void Reset()
    {
        if (_disposed) return;
        _ffmpeg.PacketUnref(_packet);
        _ffmpeg.FrameUnref(_frame);
        _ffmpeg.FlushBuffers(_codecContext);
    }

    private void EnsureConverter(int width, int height, int format)
    {
        if (_swsContext != 0 && _swsWidth == width &&
            _swsHeight == height && _swsFormat == format)
            return;
        if (_swsContext != 0)
        {
            _ffmpeg.SwsFreeContext(_swsContext);
            _swsContext = 0;
        }
        _swsContext = _ffmpeg.SwsGetContext(width, height, format, width, height);
        if (_swsContext == 0)
            throw new InvalidOperationException(
                $"FFmpeg sws_getContext failed: {width}x{height}, format={format}. ");
        _swsWidth = width;
        _swsHeight = height;
        _swsFormat = format;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(FfmpegVideoDecoder));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_swsContext != 0)
            _ffmpeg.SwsFreeContext(_swsContext);
        _swsContext = 0;
        if (_packet != 0)
            _ffmpeg.PacketFree(ref _packet);
        if (_frame != 0)
            _ffmpeg.FrameFree(ref _frame);
        if (_codecContext != 0)
            _ffmpeg.FreeContext(ref _codecContext);
        if (_sourceData != 0) Marshal.FreeHGlobal(_sourceData);
        if (_sourceStride != 0) Marshal.FreeHGlobal(_sourceStride);
        if (_destinationData != 0) Marshal.FreeHGlobal(_destinationData);
        if (_destinationStride != 0) Marshal.FreeHGlobal(_destinationStride);
        _ffmpeg.Dispose();
    }
}

internal sealed class TutkVideoPipeline : IDisposable
{
    private const int EncodedQueueCapacity = 64;
    private const long EncodedQueueMaximumBytes = 64L * 1024 * 1024;
    private const int DecodedQueueCapacity = 12;
    private const double MaximumEncodedAgeMs = 1_000;

    private readonly System.Threading.Timer _presentationTimer;
    private readonly object _schedulerGate = new();
    private readonly DecodedVideoBufferPool _bufferPool = new();
    private readonly TimingSamples _decodeSamples = new();
    private readonly TimingSamples _conversionSamples = new();
    private readonly TimingSamples _presentSamples = new();
    private readonly TimingSamples _schedulerTickSamples = new();
    private readonly VideoPlaybackScheduler _scheduler = new(125);
    private string? _ffmpegDirectory;
    private SpscEncodedFrameQueue _encodedQueue =
        new(EncodedQueueCapacity, EncodedQueueMaximumBytes);
    private DecodedVideoFrameQueue _decodedQueue =
        new(DecodedQueueCapacity);
    private CancellationTokenSource? _pipelineCancellation;
    private Task? _decoderTask;
    private int _sessionGeneration;
    private int _stopping = 1;
    private int _recoveryRequested;
    private int _clockResetRequested;
    private uint? _lastSubmittedFrameNumber;
    private int _currentCodecId;
    private long _lastSchedulerTickTimestamp;
    private TaskCompletionSource<Bitmap>? _captureRequest;
    private Func<DecodedVideoFrame, bool>? _frameSink;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _hasSourceFrame;
    private long _decodedFrames;
    private long _presentedFrames;
    private long _totalDecodedFrames;
    private long _totalPresentedFrames;
    private long _lastSubmittedFrameTimestamp;
    private long _frameNumberGaps;
    private long _decoderErrors;
    private long _decoderResets;
    private long _droppedEncodedFrames;
    private long _droppedDecodedFrames;
    private long _decodedQueueOverflowDrops;
    private long _decodedQueueOverflowTotal;
    private long _dueFrameCoalescedDrops;
    private long _recoveryFrameDrops;
    private long _schedulerRecoveries;
    private long _lastPresentationLatencyBits;
    private long _statsStart;
    private long _allocatedBytesStart;
    private int _gcCollectionsStart;
    private int _disposed;

    public TutkVideoPipeline()
    {
        _presentationTimer = new System.Threading.Timer(_ => PresentDueFrames(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public event Action<Exception>? Failed;
    public event Action<string>? Info;
    public Func<DecodedVideoFrame, bool>? FrameSink
    {
        get => Volatile.Read(ref _frameSink);
        set => Volatile.Write(ref _frameSink, value);
    }

    public void Configure(ITutkSettings settings)
    {
        _ffmpegDirectory = settings.TutkDirectory.Trim();
        _scheduler.SetTargetBufferMs(settings.VideoTargetBufferMs);
    }

    public void StartSession(int sessionGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(TutkVideoPipeline));
        if (!StopSession())
            throw new InvalidOperationException("Previous TUTK decoder still running. Cannot start. ");
        _sessionGeneration = sessionGeneration;
        _encodedQueue = new SpscEncodedFrameQueue(
            EncodedQueueCapacity, EncodedQueueMaximumBytes);
        _decodedQueue = new DecodedVideoFrameQueue(DecodedQueueCapacity);
        _lastSubmittedFrameNumber = null;
        _currentCodecId = 0;
        _scheduler.Start(Stopwatch.GetTimestamp());
        _lastSchedulerTickTimestamp = 0;
        Interlocked.Exchange(ref _totalDecodedFrames, 0);
        Interlocked.Exchange(ref _totalPresentedFrames, 0);
        Interlocked.Exchange(ref _lastSubmittedFrameTimestamp, 0);
        _clockResetRequested = 0;
        Volatile.Write(ref _sourceWidth, 0);
        Volatile.Write(ref _sourceHeight, 0);
        Volatile.Write(ref _hasSourceFrame, 0);
        _recoveryRequested = 0;
        Interlocked.Exchange(ref _droppedDecodedFrames, 0);
        Interlocked.Exchange(ref _decodedQueueOverflowDrops, 0);
        Interlocked.Exchange(ref _decodedQueueOverflowTotal, 0);
        Interlocked.Exchange(ref _dueFrameCoalescedDrops, 0);
        Interlocked.Exchange(ref _recoveryFrameDrops, 0);
        Interlocked.Exchange(ref _schedulerRecoveries, 0);
        _statsStart = Stopwatch.GetTimestamp();
        _allocatedBytesStart = GC.GetTotalAllocatedBytes(false);
        _gcCollectionsStart = TotalGcCollections();
        Interlocked.Exchange(ref _stopping, 0);
        _pipelineCancellation = new CancellationTokenSource();
        var cancellation = _pipelineCancellation.Token;
        _decoderTask = Task.Run(() => DecodeLoop(cancellation), cancellation);
        _presentationTimer.Change(0, 15);
    }

    public bool SubmitFrame(TutkVideoFrame frame)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopping) != 0 ||
            frame.SessionGeneration != _sessionGeneration ||
            frame.ValidLength <= 0 || frame.ValidLength > frame.Data.Length)
            return false;

        if (_lastSubmittedFrameNumber is { } previous)
        {
            var delta = unchecked(frame.FrameNumber - previous);
            if (delta > 1 && delta < 0x80000000)
                Interlocked.Add(ref _frameNumberGaps, delta - 1);
        }
        _lastSubmittedFrameNumber = frame.FrameNumber;
        Interlocked.Exchange(ref _lastSubmittedFrameTimestamp, frame.ReceivedTimestamp);

        if (_encodedQueue.TryEnqueue(frame))
            return true;

        var cleared = _encodedQueue.Clear();
        Interlocked.Add(ref _droppedEncodedFrames, cleared + 1);
        Volatile.Write(ref _recoveryRequested, 1);
        if (frame.IsKeyFrame)
            return _encodedQueue.TryEnqueue(frame);
        return false;
    }

    public TutkNativeVideoDiagnostics GetDiagnosticsSnapshot()
    {
        var elapsedSeconds = Math.Max(
            0.001,
            Stopwatch.GetElapsedTime(_statsStart).TotalSeconds);
        var decoded = Interlocked.Exchange(ref _decodedFrames, 0);
        var presented = Interlocked.Exchange(ref _presentedFrames, 0);
        var gaps = Interlocked.Exchange(ref _frameNumberGaps, 0);
        var errors = Interlocked.Exchange(ref _decoderErrors, 0);
        var resets = Interlocked.Exchange(ref _decoderResets, 0);
        var droppedEncoded = Interlocked.Exchange(ref _droppedEncodedFrames, 0);
        var droppedDecoded = Interlocked.Exchange(ref _droppedDecodedFrames, 0);
        var overflowDrops = Interlocked.Exchange(ref _decodedQueueOverflowDrops, 0);
        var coalescedDrops = Interlocked.Exchange(ref _dueFrameCoalescedDrops, 0);
        var recoveryDrops = Interlocked.Exchange(ref _recoveryFrameDrops, 0);
        var schedulerRecoveries = Interlocked.Exchange(ref _schedulerRecoveries, 0);
        var decodeSamples = _decodeSamples.SnapshotAndReset();
        var conversionSamples = _conversionSamples.SnapshotAndReset();
        var presentSamples = _presentSamples.SnapshotAndReset();
        var schedulerTickSamples = _schedulerTickSamples.SnapshotAndReset();
        var scheduler = _scheduler.GetSnapshot();
        var encoded = _encodedQueue.GetSnapshot();
        var decodedQueue = _decodedQueue.GetSnapshot();
        var lastLatency = BitConverter.Int64BitsToDouble(
            Interlocked.Read(ref _lastPresentationLatencyBits));
        var allocated = Math.Max(
            0,
            GC.GetTotalAllocatedBytes(false) - _allocatedBytesStart);
        var gcCollections = Math.Max(0, TotalGcCollections() - _gcCollectionsStart);
        _statsStart = Stopwatch.GetTimestamp();

        return new TutkNativeVideoDiagnostics(
            DecodedFps: decoded / elapsedSeconds,
            PresentedFps: presented / elapsedSeconds,
            EncodedQueueDepth: encoded.Depth,
            EncodedQueueBytes: encoded.Bytes,
            EncodedQueueMaxAgeMs: encoded.OldestAgeMs,
            DecodedQueueDepth: decodedQueue.Depth,
            DecodedQueueDurationMs: decodedQueue.DurationMs,
            PresentationLatencyMs: lastLatency,
            FrameNumberGaps: gaps,
            DecoderErrors: errors,
            DecoderResets: resets,
            DroppedEncodedFrames: droppedEncoded,
            DroppedDecodedFrames: droppedDecoded,
            DecodedQueueOverflowDrops: overflowDrops,
            DueFrameCoalescedDrops: coalescedDrops,
            RecoveryFrameDrops: recoveryDrops,
            SchedulerRecoveries: schedulerRecoveries,
            SchedulerState: scheduler.State.ToString(),
            SchedulerTickP50Ms: schedulerTickSamples.P50,
            SchedulerTickP95Ms: schedulerTickSamples.P95,
            TargetPts100ns: scheduler.TargetPts100ns,
            OldestPts100ns: scheduler.OldestPts100ns,
            NewestPts100ns: scheduler.NewestPts100ns,
            SchedulerPhaseErrorMs: scheduler.PhaseErrorMs,
            SchedulerBufferSpanMs: scheduler.BufferSpanMs,
            MsSinceLastHandoff: scheduler.MsSinceHandoff,
            LastSchedulerRecoveryReason: scheduler.LastRecoveryReason,
            LastSchedulerRecoveryMagnitudeMs: scheduler.LastRecoveryMagnitudeMs,
            PtsSource: "frame_number_synthetic_30fps",
            DecodeP50Ms: decodeSamples.P50,
            DecodeP95Ms: decodeSamples.P95,
            ConversionP50Ms: conversionSamples.P50,
            ConversionP95Ms: conversionSamples.P95,
            PresentP50Ms: presentSamples.P50,
            PresentP95Ms: presentSamples.P95,
            AllocatedBytes: allocated,
            GcCollections: gcCollections,
            CodecId: Volatile.Read(ref _currentCodecId) == 0
                ? null
                : Volatile.Read(ref _currentCodecId),
            DecoderBackend: "FFmpeg software",
            RendererBackend: "WinForms BGRA (GDI+)");
    }

    public TutkVideoPipelineSnapshot GetPipelineSnapshot()
    {
        var encoded = _encodedQueue.GetSnapshot();
        var decoded = _decodedQueue.GetSnapshot();
        var lastFrameTimestamp = Interlocked.Read(ref _lastSubmittedFrameTimestamp);
        var lastFrameAgeMs = lastFrameTimestamp == 0
            ? (double?)null
            : Stopwatch.GetElapsedTime(lastFrameTimestamp).TotalMilliseconds;

        return new TutkVideoPipelineSnapshot(
            DecodedFrames: Interlocked.Read(ref _totalDecodedFrames),
            DisplayedFrames: Interlocked.Read(ref _totalPresentedFrames),
            ReceiveQueueDepth: encoded.Depth,
            DecodeQueueDepth: decoded.Depth,
            LastFrameAgeMs: lastFrameAgeMs);
    }

    public bool StopSession()
    {
        Interlocked.Exchange(ref _stopping, 1);
        _presentationTimer.Change(Timeout.Infinite, Timeout.Infinite);
        lock (_schedulerGate) { }
        var cancellation = Interlocked.Exchange(ref _pipelineCancellation, null);
        _encodedQueue.Complete();
        cancellation?.Cancel();
        var decoderTask = Interlocked.Exchange(ref _decoderTask, null);
        if (decoderTask is not null && Task.CurrentId != decoderTask.Id)
        {
            try
            {
                if (!decoderTask.Wait(TimeSpan.FromSeconds(3)))
                {
                    // Do not dispose the cancellation source or start a new
                    // pipeline while the old worker can still access its
                    // queue fields. The next StartSession call will retry
                    // the stop and fail closed if it is still running.
                    Interlocked.CompareExchange(ref _decoderTask, decoderTask, null);
                    if (cancellation is not null)
                        Interlocked.CompareExchange(
                            ref _pipelineCancellation, cancellation, null);
                    RaiseError(new TimeoutException(
                        "TUTK Decoder did not stop within 3 seconds. "));
                    return false;
                }
            }
            catch (Exception exception)
            {
                RaiseError(exception);
            }
        }
        cancellation?.Dispose();
        _encodedQueue.Clear();
        _decodedQueue.Clear();
        _scheduler.Stop();
        Volatile.Write(ref _hasSourceFrame, 0);
        Volatile.Write(ref _sourceWidth, 0);
        Volatile.Write(ref _sourceHeight, 0);
        Interlocked.Exchange(ref _captureRequest, null)?.TrySetException(
            new InvalidOperationException("TUTK Session stopped. Snapshot canceled."));
        return true;
    }

    public bool HasSourceFrame => Volatile.Read(ref _hasSourceFrame) != 0;
    public Size SourceFrameSize => new(Volatile.Read(ref _sourceWidth), Volatile.Read(ref _sourceHeight));

    public async Task<Bitmap> CaptureNextSourceBitmapAsync(CancellationToken cancellationToken = default)
    {
        var request = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _captureRequest, request, null) is not null)
            throw new InvalidOperationException("Snapshot already pending. ");
        try
        {
            if (!HasSourceFrame)
                throw new InvalidOperationException("No video frame yet.");
            return await request.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        }
        finally { Interlocked.CompareExchange(ref _captureRequest, null, request); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            StopSession();
            _presentationTimer.Dispose();
        }
    }

    private void DecodeLoop(CancellationToken cancellationToken)
    {
        FfmpegVideoDecoder? decoder = null;
        var decoderCodecId = 0;
        var waitingForKeyFrame = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_encodedQueue.WaitDequeue(cancellationToken, out var encoded) ||
                    encoded is null)
                    break;

                if (Volatile.Read(ref _recoveryRequested) != 0)
                {
                    Volatile.Write(ref _recoveryRequested, 0);
                    _encodedQueue.Clear();
                    var discarded = _decodedQueue.Clear();
                    if (discarded > 0)
                    {
                        Interlocked.Add(ref _recoveryFrameDrops, discarded);
                        Interlocked.Add(ref _droppedDecodedFrames, discarded);
                    }
                    decoder?.Reset();
                    if (decoder is not null)
                        Interlocked.Increment(ref _decoderResets);
                    waitingForKeyFrame = true;
                    Volatile.Write(ref _clockResetRequested, 1);
                }

                if (_encodedQueue.GetSnapshot().OldestAgeMs > MaximumEncodedAgeMs)
                {
                    Interlocked.Increment(ref _droppedEncodedFrames);
                    Volatile.Write(ref _recoveryRequested, 1);
                    continue;
                }

                if (waitingForKeyFrame && !encoded.IsKeyFrame)
                {
                    Interlocked.Increment(ref _droppedEncodedFrames);
                    continue;
                }

                if (decoder is null || decoderCodecId != encoded.CodecId)
                {
                    decoder?.Dispose();
                    decoder = FfmpegVideoDecoder.CreateForCodec(
                        _ffmpegDirectory,
                        encoded.CodecId,
                        _bufferPool,
                        _conversionSamples);
                    decoderCodecId = encoded.CodecId;
                    RaiseInfo($"FFmpeg Decoder ready: {decoder.VersionSummary}, codec={encoded.CodecId}. ");
                    waitingForKeyFrame = true;
                }

                if (waitingForKeyFrame && !encoded.IsKeyFrame)
                {
                    Interlocked.Increment(ref _droppedEncodedFrames);
                    continue;
                }

                var decodeStart = Stopwatch.GetTimestamp();
                try
                {
                    decoder.Decode(encoded, decodedFrame =>
                    {
                        if (Volatile.Read(ref _stopping) != 0)
                        {
                            decodedFrame.Dispose();
                            return;
                        }

                        Volatile.Write(ref _currentCodecId, decodedFrame.CodecId);
                        Interlocked.Increment(ref _decodedFrames);
                        Interlocked.Increment(ref _totalDecodedFrames);
                        _decodedQueue.TryEnqueue(decodedFrame, out var droppedOldest);
                        if (droppedOldest)
                        {
                            Interlocked.Increment(ref _droppedDecodedFrames);
                            Interlocked.Increment(ref _decodedQueueOverflowDrops);
                            Interlocked.Increment(ref _decodedQueueOverflowTotal);
                        }
                    });
                    _decodeSamples.Add(
                        Stopwatch.GetElapsedTime(decodeStart).TotalMilliseconds);
                    waitingForKeyFrame = false;
                }
                catch (Exception exception)
                {
                    Interlocked.Increment(ref _decoderErrors);
                    decoder.Reset();
                    Interlocked.Increment(ref _decoderResets);
                    var discarded = _decodedQueue.Clear();
                    if (discarded > 0)
                    {
                        Interlocked.Add(ref _recoveryFrameDrops, discarded);
                        Interlocked.Add(ref _droppedDecodedFrames, discarded);
                    }
                    waitingForKeyFrame = true;
                    Volatile.Write(ref _clockResetRequested, 1);
                    RaiseError(exception);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref _decoderErrors);
            RaiseError(exception);
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    private void PresentDueFrames()
    {
        lock (_schedulerGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopping) != 0)
                return;

            var now = Stopwatch.GetTimestamp();
            var previousTick = Interlocked.Exchange(ref _lastSchedulerTickTimestamp, now);
            if (previousTick != 0)
                _schedulerTickSamples.Add(Stopwatch.GetElapsedTime(previousTick, now).TotalMilliseconds);

            if (Interlocked.Exchange(ref _clockResetRequested, 0) != 0)
            {
                var discarded = _decodedQueue.Clear();
                if (discarded > 0)
                {
                    Interlocked.Add(ref _recoveryFrameDrops, discarded);
                    Interlocked.Add(ref _droppedDecodedFrames, discarded);
                }
                _scheduler.Start(now);
            }

            var snapshot = _decodedQueue.GetSnapshot();
            var decision = _scheduler.Tick(
                now,
                Stopwatch.Frequency,
                new VideoPlaybackQueueRange(
                    snapshot.Depth, snapshot.OldestPts100ns, snapshot.NewestPts100ns),
                DecodedQueueCapacity,
                Interlocked.Read(ref _decodedQueueOverflowTotal),
                Interlocked.Read(ref _totalDecodedFrames),
                Interlocked.Read(ref _totalPresentedFrames));
            if (!decision.HasTarget)
                return;

            if (decision.Reanchored)
                Interlocked.Increment(ref _schedulerRecoveries);

            DecodedVideoFrame? selected = null;
            var droppedCandidates = 0;
            while (_decodedQueue.TryDequeueDue(decision.TargetPts100ns, out var due) && due is not null)
            {
                selected?.Dispose();
                selected = due;
                droppedCandidates++;
            }

            if (droppedCandidates > 1)
            {
                var skipped = droppedCandidates - 1;
                Interlocked.Add(ref _droppedDecodedFrames, skipped);
                if (decision.Reanchored)
                    Interlocked.Add(ref _recoveryFrameDrops, skipped);
                else
                    Interlocked.Add(ref _dueFrameCoalescedDrops, skipped);
            }

            if (selected is not null)
            {
                var pts = selected.Pts100ns;
                var transferred = PresentFrame(selected);
                _scheduler.MarkFrameHandedOff(pts, Stopwatch.GetTimestamp(), transferred);
            }
        }
    }

    private bool PresentFrame(DecodedVideoFrame frame)
    {
        try
        {
            var presentStart = Stopwatch.GetTimestamp();
            var receivedTimestamp = frame.ReceivedTimestamp;
            var codecId = frame.CodecId;
            var latency = Stopwatch.GetElapsedTime(receivedTimestamp).TotalMilliseconds;
            Volatile.Write(ref _sourceWidth, frame.Width);
            Volatile.Write(ref _sourceHeight, frame.Height);
            Volatile.Write(ref _hasSourceFrame, 1);
            var capture = Interlocked.Exchange(ref _captureRequest, null);
            if (capture is not null)
            {
                try { capture.TrySetResult(CopyFrameToBitmap(frame)); }
                catch (Exception error) { capture.TrySetException(error); }
            }

            var transferred = FrameSink?.Invoke(frame) == true;
            _presentSamples.Add(
                Stopwatch.GetElapsedTime(presentStart).TotalMilliseconds);
            if (transferred)
            {
                Interlocked.Increment(ref _presentedFrames);
                Interlocked.Increment(ref _totalPresentedFrames);
            }
            Interlocked.Exchange(
                ref _lastPresentationLatencyBits,
                BitConverter.DoubleToInt64Bits(latency));
            Volatile.Write(ref _currentCodecId, codecId);
            if (!transferred) frame.Dispose();
            return transferred;
        }
        catch (Exception exception)
        {
            frame.Dispose();
            RaiseError(exception);
            return false;
        }
    }

    internal static Bitmap CopyFrameToBitmap(DecodedVideoFrame frame)
    {
        var bitmap = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, frame.Width, frame.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < frame.Height; y++)
                Marshal.Copy(frame.Buffer, y * frame.Stride,
                    IntPtr.Add(data.Scan0, y * data.Stride), frame.Width * 4);
        }
        catch
        {
            bitmap.UnlockBits(data);
            bitmap.Dispose();
            throw;
        }
        bitmap.UnlockBits(data);
        return bitmap;
    }

    private void RaiseError(Exception exception)
    {
        try { Failed?.Invoke(exception); } catch { }
    }

    private void RaiseInfo(string message)
    {
        try { Info?.Invoke(message); } catch { }
    }

    private static int TotalGcCollections() =>
        GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);

}
