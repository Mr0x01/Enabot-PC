using System.Diagnostics;
using System.Threading.Channels;

namespace Enabot.Tutk;

internal sealed record CaptureResult(
    string Path,
    long Frames,
    Exception? Error,
    long AudioSamples = 0,
    string? OperationId = null);

internal sealed class SourceVideoCapture
{
    private readonly object _gate = new();
    private readonly Dictionary<int, byte[]> _parameters = new();
    private SourceRecording? _recording;
    private readonly HashSet<SourceRecording> _pending = new();
    private int _codec;
    private readonly bool _requireAudio;
    private CaptureAudioFormat? _audioFormat;
    private long _lastAudio;
    private int _width, _height;
    public SourceVideoCapture(bool requireAudio = false) => _requireAudio = requireAudio;
    public bool AudioReady { get { lock (_gate) return _audioFormat is not null && Stopwatch.GetElapsedTime(_lastAudio).TotalSeconds < 3; } }
    public void SetVideoDimensions(int width, int height) { lock (_gate) { _width = width; _height = height; } }
    public void InvalidateAudio() { lock (_gate) { _audioFormat = null; _lastAudio = 0; } }
    public void SubmitAudio(TutkAudioFrame frame)
    {
        lock (_gate)
        {
            _audioFormat = new CaptureAudioFormat(frame.SampleRate, frame.Channels);
            _lastAudio = frame.ReceivedTimestamp;
            _recording?.SubmitAudio(frame);
        }
    }
    public event Action<CaptureResult>? RecordingEnded;
    public bool IsRecording { get { lock (_gate) return _recording is not null; } }
    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "Capture");

    public static string NewPath(string extension)
    {
        Directory.CreateDirectory(DirectoryPath);
        return Path.Combine(DirectoryPath, $"capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.{extension}");
    }

    public string StartRecording(string? operationId = null)
    {
        lock (_gate)
        {
            if (_recording is not null) throw new InvalidOperationException("Already recording.");
            if (_requireAudio && (!AudioReady || _width <= 0 || _height <= 0))
                throw new InvalidOperationException("Waiting for robot audio/video before recording.");
            var recording = new SourceRecording(NewPath(_requireAudio ? "mkv" : "ts"),
                _requireAudio ? _audioFormat : null, _width, _height,
                operationId ?? Guid.NewGuid().ToString("N"));
            _recording = recording;
            _pending.Add(recording);
            _ = ObserveCompletion(recording);
            return recording.Path;
        }
    }

    private async Task ObserveCompletion(SourceRecording recording)
    {
        var result = await recording.Completion.ConfigureAwait(false);
        lock (_gate)
        {
            if (ReferenceEquals(_recording, recording)) _recording = null;
            _pending.Remove(recording);
        }
        RecordingEnded?.Invoke(result);
    }

    public Task<CaptureResult?> StopRecordingAsync()
    {
        lock (_gate)
        {
            var pending = _pending.ToArray();
            _recording = null;
            foreach (var recording in pending) recording.Complete();
            return Wait(pending);
        }
        static async Task<CaptureResult?> Wait(SourceRecording[] recordings)
        {
            var results = await Task.WhenAll(recordings.Select(r => r.Completion)).ConfigureAwait(false);
            return results.LastOrDefault();
        }
    }

    public void ResetSession()
    {
        lock (_gate) { _parameters.Clear(); _codec = 0; _audioFormat = null; _lastAudio = 0; _width = _height = 0; }
    }

    // Called before the display/decode queue, so UI dropping frames cannot
    // remove frames from the recording. Received arrays are immutable.
    public void Submit(byte[] data, int length, int codec, bool keyFrame, long receivedTimestamp)
    {
        if (length <= 0 || length > data.Length) return;
        lock (_gate)
        {
            if (_codec != codec) { _parameters.Clear(); _codec = codec; }
            var units = AnnexBUnits(data, length, codec);
            foreach (var (offset, count, type) in units)
                if (IsParameter(codec, type)) _parameters[type] = data.AsSpan(offset, count).ToArray();
            var recording = _recording;
            if (recording is null) return;
            // Inspect NALs rather than relying exclusively on the SDK flag.
            var randomAccess = units.Any(u => codec == 78 ? u.Type == 5 : u.Type is >= 16 and <= 21);
            var parametersReady = codec == 78
                ? _parameters.ContainsKey(7) && _parameters.ContainsKey(8)
                : _parameters.ContainsKey(32) && _parameters.ContainsKey(33) && _parameters.ContainsKey(34);
            recording.Submit(data, length, codec, randomAccess, parametersReady,
                _parameters.OrderBy(p => p.Key).Select(p => p.Value).ToArray(), receivedTimestamp);
        }
    }

    internal static List<(int Offset, int Count, int Type)> AnnexBUnits(byte[] data, int length, int codec)
    {
        var starts = new List<(int Offset, int Header)>();
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            var header = data[i + 2] == 1 ? i + 3
                : data[i + 2] == 0 && data[i + 3] == 1 ? i + 4 : -1;
            if (header < 0 || header >= length) continue;
            starts.Add((i, header));
            i = header - 1;
        }
        var units = new List<(int, int, int)>();
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1].Offset : length;
            var type = codec == 78 ? data[start.Header] & 31 : (data[start.Header] >> 1) & 63;
            units.Add((start.Offset, end - start.Offset, type));
        }
        return units;
    }

    private static bool IsParameter(int codec, int type) => codec == 78 ? type is 7 or 8 : type is 32 or 33 or 34;
}

internal sealed class SourceRecording
{
    private sealed record Packet(byte[] Data, int Length, long Timestamp, bool KeyFrame, byte[][] Parameters, bool Audio = false);
    private readonly Channel<Packet> _queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(180)
    {
        SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly FileStream _stream;
    private long _pendingBytes;
    private int _codec;
    private bool _started;
    private byte[][]? _initialParameters;
    private Exception? _error;
    private readonly CaptureAudioFormat? _audioFormat;
    private readonly int _width, _height;
    private readonly string _operationId;
    public string Path { get; }
    public Task<CaptureResult> Completion { get; }

    public SourceRecording(
        string path,
        CaptureAudioFormat? audioFormat = null,
        int width = 0,
        int height = 0,
        string? operationId = null)
    {
        Path = path;
        _operationId = operationId ?? Guid.NewGuid().ToString("N");
        _audioFormat = audioFormat; _width = width; _height = height;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024);
        Completion = Task.Run(WriteLoop);
    }

    public void Submit(byte[] data, int length, int codec, bool randomAccess,
        bool parametersReady, byte[][] parameters, long timestamp)
    {
        if (codec is not (78 or 80)) { Fail(new NotSupportedException($"Unsupported recording format codec={codec}.")); return; }
        if (_started && codec != _codec) { Fail(new InvalidOperationException("codec changed. Restart recording.")); return; }
        if (_started && _audioFormat is not null && _initialParameters is { } initial &&
            (initial.Length != parameters.Length || initial.Where((p, i) => !p.SequenceEqual(parameters[i])).Any()))
        { Fail(new InvalidOperationException("Video settings changed. Stopped MKV recording. Start again.")); return; }
        var first = !_started;
        if (first)
        {
            if (!randomAccess || !parametersReady) return;
            _started = true;
            _codec = codec;
            _initialParameters = parameters;
        }
        var packet = new Packet(data, length, timestamp, randomAccess, first ? parameters : Array.Empty<byte[]>());
        Enqueue(packet);
    }

    public void SubmitAudio(TutkAudioFrame frame)
    {
        if (_audioFormat is null || !_started) return;
        if (frame.SampleRate != _audioFormat.SampleRate || frame.Channels != _audioFormat.Channels)
        { Fail(new InvalidDataException("Audio changed. Restart recording.")); return; }
        if (frame.Pcm.Length % (frame.Channels * 2) != 0)
        { Fail(new InvalidDataException("Recording PCM incomplete data.")); return; }
        Enqueue(new Packet(frame.Pcm, frame.Pcm.Length, frame.ReceivedTimestamp, true, Array.Empty<byte[]>(), true));
    }

    private void Enqueue(Packet packet)
    {
        var length = packet.Length;
        if (Interlocked.Add(ref _pendingBytes, length) > 32 * 1024 * 1024 || !_queue.Writer.TryWrite(packet))
        {
            Interlocked.Add(ref _pendingBytes, -length);
            Fail(new IOException("Recording stopped because the write queue is full."));
        }
    }

    private void Fail(Exception error)
    {
        Interlocked.CompareExchange(ref _error, error, null);
        Complete();
    }

    public void Complete() => _queue.Writer.TryComplete();

    private async Task<CaptureResult> WriteLoop()
    {
        long frames = 0, origin = 0, lastPts = -1, audioSamples = 0;
        MatroskaAudioVideoWriter? matroska = null;
        try
        {
            MpegTsVideoWriter? muxer = null;
            await foreach (var packet in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Add(ref _pendingBytes, -packet.Length);
                if (packet.Audio)
                {
                    if (matroska is null || packet.Timestamp < origin) continue;
                    matroska.WriteAudio(packet.Data.AsSpan(0, packet.Length),
                        (long)Math.Round((packet.Timestamp - origin) * 1000d / Stopwatch.Frequency),
                        _audioFormat!.SampleRate, _audioFormat.Channels);
                    audioSamples += packet.Length / (_audioFormat.Channels * 2);
                    continue;
                }
                if (frames == 0) origin = packet.Timestamp;
                // Preserve arrival-time gaps; do not derive time from the UI
                // frame rate or the SDK's synthetic 30fps presentation PTS.
                var pts = Math.Max(lastPts + 1, (long)Math.Round((packet.Timestamp - origin) * 90000d / Stopwatch.Frequency));
                lastPts = pts;
                if (_audioFormat is not null)
                {
                    matroska ??= new MatroskaAudioVideoWriter(_stream, _codec, _width, _height, _audioFormat, packet.Parameters);
                    matroska.WriteVideo(packet.Data.AsSpan(0, packet.Length), pts / 90, packet.KeyFrame);
                }
                else
                {
                    muxer ??= new MpegTsVideoWriter(_stream, _codec);
                    foreach (var parameter in packet.Parameters) muxer.AppendPrefix(parameter);
                    muxer.WriteFrame(packet.Data.AsSpan(0, packet.Length), pts, packet.KeyFrame);
                }
                frames++;
            }
            if (frames == 0 && _error is null)
                _error = new InvalidOperationException("No complete keyframe. Video unavailable.");
            if (_audioFormat is not null && audioSamples == 0 && _error is null)
                _error = new InvalidOperationException("No audio received during recording.");
            matroska?.Finish();
            _stream.Flush(true);
        }
        catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
        finally
        {
            try { matroska?.Finish(); }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out _)) { }
            try { _stream.Dispose(); }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
        }
        return new CaptureResult(Path, frames, _error, audioSamples, _operationId);
    }
}
