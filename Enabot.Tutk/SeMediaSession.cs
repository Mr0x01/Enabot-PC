using System.Diagnostics;
using System.Threading.Channels;

namespace Enabot.Tutk;

internal sealed class SeMediaSession : IAsyncDisposable, IDisposable
{
    private sealed class PendingRequest(byte opcode, bool isBurst)
    {
        public byte Opcode { get; } = opcode;
        public bool IsBurst { get; } = isBurst;
        public Channel<SeMediaPacket> Responses { get; } = Channel.CreateBounded<SeMediaPacket>(
            new BoundedChannelOptions(isBurst ? 128 : 1) { SingleReader = true });
    }

    private sealed record DirectorySpec(string Path);

    private static readonly DirectorySpec[] SupportedDirectories =
    [
        new("/DICM"),
        new("/DICM/ELECPET"),
        new("/RECORD"),
        new("/RECORD/ELECPET")
    ];

    private const int ReceiveBufferBytes = 64 * 1024;
    private const int RequestTimeoutMilliseconds = 5000;
    private const int CleanupTimeoutMilliseconds = 60_000;
    private const int NoFileSessionsAvailable = 5;
    private static readonly int[] KnownFileErrorCodes = [1, 6, 10];

    private readonly TutkNativeApi _native;
    private readonly int _sid;
    private readonly int _avIndex;
    private readonly int _robotId;
    private readonly Func<bool> _isCurrent;
    private readonly Action<SeMediaSession> _onClosed;
    private readonly object _pendingGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _receiveCancellation = new();
    private readonly HashSet<string> _knownDevicePaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _knownPathsGate = new();
    private PendingRequest? _pending;
    private Task? _receiveTask;
    private Task? _disposeTask;
    private int _nextSequence;
    private int _disposed;
    private int _faulted;
    private int _receiveFailureRaised;
    private int _closedCallbackRaised;

    public event Action<string>? Info;
    public event Action<Exception>? Failed;
    public event Action<long, long?>? DownloadProgress;
    public int SessionGeneration { get; }
    public int Sid => _sid;
    public int AvIndex => _avIndex;
    public bool IsUsable =>
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _faulted) == 0 &&
        _isCurrent();

    internal SeMediaSession(
        TutkNativeApi native,
        int sid,
        int avIndex,
        int robotId,
        int sessionGeneration,
        Func<bool> isCurrent,
        Action<SeMediaSession> onClosed)
    {
        _native = native;
        _sid = sid;
        _avIndex = avIndex;
        _robotId = robotId;
        SessionGeneration = sessionGeneration;
        _isCurrent = isCurrent;
        _onClosed = onClosed;
    }

    internal void Start()
    {
        if (_receiveTask is not null)
            throw new InvalidOperationException("SE Album receiver already running. ");
        _receiveTask = Task.Run(() => ReceiveLoop(_receiveCancellation.Token));
        WriteDiagnostic("se_media_receive_begin", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["mediaAvIndex"] = _avIndex,
            ["sessionGeneration"] = SessionGeneration,
            ["robotId"] = SensitiveDataMasker.MaskRobotId(_robotId),
            ["channel"] = 4,
            ["receiveBufferBytes"] = ReceiveBufferBytes
        });
    }

    public async Task<IReadOnlyList<SeMediaEntry>> ListAllAsync(
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUsable();
            var items = new Dictionary<string, SeMediaEntry>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var directory in SupportedDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = 0;
                var seenPageSignatures = new HashSet<string>(StringComparer.Ordinal);
                var completed = false;

                for (var pageNumber = 0;
                     pageNumber < SeMediaProtocol.DirectoryPageLimit;
                     pageNumber++)
                {
                    // Drain an already-sent page before reusing the channel. A late
                    // opcode 3 reply could otherwise be mistaken for the next list.
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = await RequestAsync(
                        opcode: 3,
                        session: 0,
                        offset,
                        SeMediaProtocol.EncodePath(directory.Path),
                        RequestTimeoutMilliseconds,
                        CancellationToken.None).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (response.IsNak && KnownFileErrorCodes.Contains(response.ErrorCode))
                    {
                        Info?.Invoke($"Directory {directory.Path} unavailable. Skipping error {response.ErrorCode}.");
                        completed = true;
                        break;
                    }
                    EnsureAck(response, "Read directory " + directory.Path);

                    var rows = SeMediaProtocol.ParseListPage(response.Payload);
                    if (rows.Count == 0)
                    {
                        completed = true;
                        break;
                    }

                    var signature = string.Join('\0', rows);
                    if (!seenPageSignatures.Add(signature))
                        throw new InvalidDataException(
                            $"Directory {directory.Path} repeated page. Stopping. ");

                    foreach (var row in rows)
                    {
                        if (SeMediaProtocol.TryParseMediaEntry(
                                directory.Path, row, out var parsed) &&
                            parsed is not null)
                            items[parsed.DevicePath] = parsed;
                    }

                    var rowCount = rows.Count(row =>
                        row.Length > 0 &&
                        (row[0] == 'S' ? row.Length <= 1 : row.Length >= 2));
                    if (rowCount == 0)
                        throw new InvalidDataException(
                            $"Directory {directory.Path} no pagination progress. ");
                    offset = checked(offset + rowCount);
                    if (offset > 1_000_000)
                        throw new InvalidDataException(
                            $"Directory {directory.Path} page offset exceeds limit. ");
                }

                if (!completed)
                    throw new TimeoutException(
                        $"Directory {directory.Path} Page limit reached. ");
            }

            var ordered = SeMediaProtocol.PairPreviews(items.Values)
                .OrderByDescending(item => item.CapturedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            lock (_knownPathsGate)
            {
                _knownDevicePaths.Clear();
                foreach (var item in items.Values)
                    _knownDevicePaths.Add(item.DevicePath);
            }

            Info?.Invoke($"Album loaded. Photos:  {ordered.Count(x => x.Kind == SeMediaKind.Photo)} , videos:  {ordered.Count(x => x.Kind == SeMediaKind.Video)} .");
            WriteDiagnostic("se_media_list_complete", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["mediaAvIndex"] = _avIndex,
                ["sessionGeneration"] = SessionGeneration,
                ["entryCount"] = ordered.Length,
                ["photoCount"] = ordered.Count(x => x.Kind == SeMediaKind.Photo),
                ["videoCount"] = ordered.Count(x => x.Kind == SeMediaKind.Video)
            });
            return ordered;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<string> DownloadAsync(
        SeMediaEntry entry,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureKnownEntry(entry);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("Choose a download folder. ", nameof(destinationDirectory));

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var partPath = string.Empty;
        var completed = false;
        var resetNeeded = false;
        try
        {
            EnsureUsable();
            Directory.CreateDirectory(destinationDirectory);
            var finalPath = CreateUniqueDestinationPath(
                destinationDirectory, SanitizeFileName(entry.FileName));
            partPath = finalPath + ".part";
            var encodedPath = SeMediaProtocol.EncodePath(entry.DevicePath);
            Task<SeMediaPacket> OpenFileAsync() => RequestAsync(4, 0, 0, encodedPath,
                RequestTimeoutMilliseconds, cancellationToken, faultOnInterruption: false);

            resetNeeded = true;
            var open = await OpenFileAsync().ConfigureAwait(false);
            if (open.IsNak && open.ErrorCode == NoFileSessionsAvailable)
            {
                resetNeeded = false;
                await ResetFileSessionAsync().ConfigureAwait(false);
                resetNeeded = true;
                open = await OpenFileAsync().ConfigureAwait(false);
            }
            EnsureAck(open, "Open file " + entry.FileName);

            long receivedBytes;
            await using (var output = new FileStream(
                             partPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             128 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var burst = BeginRequest(SeMediaBurstDownload.Opcode, isBurst: true);
                try
                {
                    receivedBytes = await SeMediaBurstDownload.CopyAsync(
                        output, open.Session, entry.SizeBytes,
                        (offset, token) => SendRequestAsync(burst.Opcode, open.Session, offset, [], token),
                        token => ReadResponseAsync(burst, RequestTimeoutMilliseconds, token),
                        bytes => DownloadProgress?.Invoke(bytes, entry.SizeBytes),
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    EndRequest(burst);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            resetNeeded = false;
            try
            {
                await ResetFileSessionAsync().ConfigureAwait(false);
                var cleanup = await RequestAsync(
                    opcode: 15,
                    session: 0,
                    offset: 0,
                    encodedPath,
                    CleanupTimeoutMilliseconds,
                    cancellationToken).ConfigureAwait(false);
                EnsureAck(cleanup, "Close file session");
            }
            catch (Exception cleanupError) when (cleanupError is not OperationCanceledException)
            {
                Info?.Invoke("File received. Cleanup unconfirmed. This channel will reconnect.");
                MarkFaulted(cleanupError, "file-session-cleanup-unconfirmed");
            }

            File.Move(partPath, finalPath, overwrite: false);
            completed = true;
            DownloadProgress?.Invoke(receivedBytes, entry.SizeBytes ?? receivedBytes);
            WriteDiagnostic("se_media_download_complete", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["mediaAvIndex"] = _avIndex,
                ["sessionGeneration"] = SessionGeneration,
                ["bytes"] = receivedBytes,
                ["sizeKnown"] = entry.SizeBytes is > 0
            });
            return finalPath;
        }
        finally
        {
            if (resetNeeded && IsUsable)
            {
                try { await ResetFileSessionAsync().ConfigureAwait(false); }
                catch (Exception) { /* Preserve the download error. The reset already faulted the channel. */ }
            }
            if (!completed && !string.IsNullOrEmpty(partPath))
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); }
                catch { }
            }
            _operationGate.Release();
        }
    }

    private async Task ResetFileSessionAsync()
    {
        try
        {
            var reset = await RequestAsync(2, 0, 0, [], RequestTimeoutMilliseconds, CancellationToken.None,
                faultOnInterruption: false).ConfigureAwait(false);
            EnsureAck(reset, "Reset file session");
        }
        catch (Exception exception)
        {
            MarkFaulted(exception, "file-session-reset-unconfirmed");
            throw;
        }
        WriteDiagnostic("se_media_file_reset_ack", new Dictionary<string, object?>
        {
            ["sessionGeneration"] = SessionGeneration,
            ["mediaAvIndex"] = _avIndex
        });
    }

    public async Task DeleteAsync(
        SeMediaEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureKnownEntry(entry);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUsable();
            var response = await RequestAsync(
                opcode: 8,
                session: 0,
                offset: 0,
                SeMediaProtocol.EncodePath(entry.DevicePath),
                RequestTimeoutMilliseconds,
                cancellationToken).ConfigureAwait(false);
            EnsureAck(response, "Delete file " + entry.FileName);
            Info?.Invoke($"Deletion acknowledged: {entry.FileName}.Refresh to verify.");
            WriteDiagnostic("se_media_delete_ack", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["mediaAvIndex"] = _avIndex,
                ["sessionGeneration"] = SessionGeneration,
                ["kind"] = entry.KindLabel
            });
        }
        catch (TimeoutException exception)
        {
            MarkFaulted(exception, "delete-result-unknown");
            throw new TimeoutException(
                "Deletion unconfirmed. Reconnect and refresh. ", exception);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<SeMediaPacket> RequestAsync(
        byte opcode,
        byte session,
        int offset,
        byte[] payload,
        int timeoutMilliseconds,
        CancellationToken cancellationToken,
        bool faultOnInterruption = true)
    {
        var pending = BeginRequest(opcode);
        try
        {
            await SendRequestAsync(opcode, session, offset, payload, cancellationToken).ConfigureAwait(false);
            return await ReadResponseAsync(pending, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception) when (faultOnInterruption)
        {
            MarkFaulted(exception, $"request-timeout-opcode-{opcode}");
            throw;
        }
        catch (OperationCanceledException exception) when (faultOnInterruption && cancellationToken.IsCancellationRequested)
        {
            MarkFaulted(exception, $"request-cancelled-opcode-{opcode}");
            throw;
        }
        finally
        {
            EndRequest(pending);
        }
    }

    private PendingRequest BeginRequest(byte opcode, bool isBurst = false)
    {
        EnsureUsable();
        var pending = new PendingRequest(opcode, isBurst);
        lock (_pendingGate)
        {
            if (_pending is not null)
                throw new InvalidOperationException(
                    "SE Another file request is pending. ");
            _pending = pending;
        }
        return pending;
    }

    private void EndRequest(PendingRequest pending)
    {
        lock (_pendingGate)
        {
            if (ReferenceEquals(_pending, pending))
                _pending = null;
            pending.Responses.Writer.TryComplete();
        }
    }

    private async Task SendRequestAsync(
        byte opcode, byte session, int offset, byte[] payload, CancellationToken cancellationToken)
    {
        EnsureUsable();
        var frame = SeMediaProtocol.CreateRequestFrame(NextSequence(), session, opcode, offset, payload);
        var sendResult = await Task.Run(
            () => _native.AvSendFrameData(_avIndex, frame, SeMediaProtocol.RequestFrameInfo),
            cancellationToken).ConfigureAwait(false);
        if (sendResult < 0)
            throw new IOException($"avSendFrameData(opcode={opcode}) failed: {sendResult}. ");
    }

    private static async Task<SeMediaPacket> ReadResponseAsync(
        PendingRequest pending, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMilliseconds);
        try
        {
            var reader = pending.Responses.Reader;
            if (await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false) && reader.TryRead(out var packet))
                return packet;
            throw new IOException("Album response queue closed.");
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Album opcode={pending.Opcode} device response timed out.", exception);
        }
    }

    private void ReceiveLoop(CancellationToken cancellationToken)
    {
        var frameData = new byte[ReceiveBufferBytes];
        var outBufferSize = new int[1];
        var outFrameSize = new int[1];
        var frameInfo = new byte[64];
        var outFrameInfoSize = new int[1];
        var frameNumber = new uint[1];
        var malformedFrames = 0;
        long timeoutCalls = 0;
        var termination = "cancelled";

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_isCurrent())
                {
                    termination = "main-session-changed";
                    FailPending(new OperationCanceledException(
                        "Main TUTK session changed. Request canceled. "));
                    break;
                }

                Array.Clear(outBufferSize);
                Array.Clear(outFrameSize);
                Array.Clear(outFrameInfoSize);
                Array.Clear(frameNumber);
                var result = _native.AvRecvFrameData2(
                    _avIndex,
                    frameData,
                    frameData.Length,
                    outBufferSize,
                    outFrameSize,
                    frameInfo,
                    frameInfo.Length,
                    outFrameInfoSize,
                    frameNumber,
                    suppressTimeoutLog: true);

                if (result <= 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        termination = "cancelled-during-native-receive";
                        break;
                    }
                    if (result is -20011 or -20012 or -20013 or -20014)
                    {
                        if (result is -20011 or -20012)
                            timeoutCalls++;
                        Thread.Sleep(5);
                        continue;
                    }

                    var failure = result switch
                    {
                        -20015 => new IOException("Robot closed SE file AV channel (-20015). "),
                        -20016 => new IOException("SE file AV channel timed out (-20016). "),
                        _ => new IOException($"SE file avRecvFrameData2 failed: {result}. ")
                    };
                    termination = $"native-error:{result}";
                    FailPending(failure);
                    MarkFaulted(failure, termination);
                    break;
                }
                if (result > frameData.Length)
                {
                    var failure = new InvalidDataException(
                        $"SE file AV returned length {result} exceeds buffer. ");
                    FailPending(failure);
                    MarkFaulted(failure, "frame-too-large");
                    break;
                }

                SeMediaPacket packet;
                try
                {
                    packet = SeMediaProtocol.ParsePacket(frameData.AsSpan(0, result));
                    malformedFrames = 0;
                }
                catch (Exception exception) when (
                    exception is InvalidDataException or ArgumentOutOfRangeException)
                {
                    malformedFrames++;
                    WriteDiagnostic("se_media_frame_rejected", new Dictionary<string, object?>
                    {
                        ["sid"] = _sid,
                        ["mediaAvIndex"] = _avIndex,
                        ["sessionGeneration"] = SessionGeneration,
                        ["frameBytes"] = result,
                        ["consecutiveMalformedFrames"] = malformedFrames,
                        ["message"] = exception.Message
                    });
                    if (malformedFrames >= 10)
                    {
                        FailPending(exception);
                        MarkFaulted(exception, "too-many-malformed-frames");
                        break;
                    }
                    continue;
                }

                byte? pendingOpcode;
                lock (_pendingGate)
                {
                    pendingOpcode = _pending?.Opcode;
                    if (_pending is { } pending && packet.RequestOpcode == pending.Opcode)
                    {
                        if (!pending.Responses.Writer.TryWrite(packet) && pending.IsBurst)
                            pending.Responses.Writer.TryComplete(new IOException("Album receive queue full."));
                        continue;
                    }
                }

                WriteDiagnostic("se_media_response_unmatched", new Dictionary<string, object?>
                {
                    ["sid"] = _sid,
                    ["mediaAvIndex"] = _avIndex,
                    ["sessionGeneration"] = SessionGeneration,
                    ["opcode"] = packet.Opcode,
                    ["requestOpcode"] = packet.RequestOpcode,
                    ["sequence"] = packet.Sequence,
                    ["pendingOpcode"] = pendingOpcode
                });
            }
        }
        catch (Exception exception)
        {
            termination = $"exception:{exception.GetType().Name}";
            FailPending(exception);
            MarkFaulted(exception, termination);
        }
        finally
        {
            WriteDiagnostic("se_media_receive_end", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["mediaAvIndex"] = _avIndex,
                ["sessionGeneration"] = SessionGeneration,
                ["termination"] = termination,
                ["timeoutCalls"] = timeoutCalls
            });
        }
    }

    private void EnsureAck(SeMediaPacket response, string operation)
    {
        if (response.IsAck)
            return;
        if (response.IsNak)
            throw new IOException(
                $"{operation} rejected by robot (code {response.ErrorCode}). ");
        throw new InvalidDataException(
            $"{operation} Unknown response opcode={response.Opcode}. ");
    }

    private void EnsureKnownEntry(SeMediaEntry entry)
    {
        SeMediaProtocol.ValidateRemotePath(entry.DevicePath);
        lock (_knownPathsGate)
        {
            if (!_knownDevicePaths.Contains(entry.DevicePath))
                throw new InvalidOperationException(
                    "Refresh the album before selecting this file. ");
        }
    }

    private void EnsureUsable()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(SeMediaSession));
        if (Volatile.Read(ref _faulted) != 0 || !_isCurrent())
            throw new InvalidOperationException(
                "Album expired. Refresh to reconnect. ");
    }

    private ushort NextSequence()
    {
        var value = Interlocked.Increment(ref _nextSequence);
        if (value > 32767)
        {
            Interlocked.Exchange(ref _nextSequence, 1);
            value = 1;
        }
        return (ushort)value;
    }

    private void FailPending(Exception exception)
    {
        PendingRequest? pending;
        lock (_pendingGate)
        {
            pending = _pending;
            _pending = null;
        }
        pending?.Responses.Writer.TryComplete(exception);
        if (Interlocked.Exchange(ref _receiveFailureRaised, 1) == 0)
            Failed?.Invoke(exception);
    }

    private void MarkFaulted(Exception exception, string reason)
    {
        if (Interlocked.Exchange(ref _faulted, 1) != 0)
            return;
        WriteDiagnostic("se_media_channel_faulted", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["mediaAvIndex"] = _avIndex,
            ["sessionGeneration"] = SessionGeneration,
            ["reason"] = reason,
            ["exceptionType"] = exception.GetType().FullName,
            ["message"] = exception.Message.Length > 240
                ? exception.Message[..240]
                : exception.Message
        });
        Info?.Invoke("Album connection error. Refresh to reconnect.");
        _ = Task.Run(async () =>
        {
            try { await DisposeAsync().ConfigureAwait(false); }
            catch { }
        });
    }

    private static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(name.Select(c =>
            invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(safe) || safe is "." or "..")
            safe = "robot-media.bin";
        return safe.Length <= 180 ? safe : safe[..180];
    }

    private static string CreateUniqueDestinationPath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path) && !File.Exists(path + ".part"))
            return path;

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 1; index < 100_000; index++)
        {
            path = Path.Combine(directory, $"{baseName} ({index}){extension}");
            if (!File.Exists(path) && !File.Exists(path + ".part"))
                return path;
        }
        throw new IOException("Cannot create a unique file name. ");
    }

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _receiveCancellation.Cancel();
        PendingRequest? pending;
        lock (_pendingGate)
        {
            pending = _pending;
            _pending = null;
        }
        pending?.Responses.Writer.TryComplete(
            new OperationCanceledException("Album closing. "));

        var stopStart = Stopwatch.GetTimestamp();
        try { _native.AvClientStop(_avIndex); }
        catch (Exception exception) { WriteCloseError("avClientStop", exception); }
        try { _native.AvClientExit(_sid, 4); }
        catch (Exception exception) { WriteCloseError("avClientExit", exception); }

        if (_receiveTask is not null)
        {
            try { await _receiveTask.ConfigureAwait(false); }
            catch (Exception exception) { WriteCloseError("receive-join", exception); }
        }

        WriteDiagnostic("se_media_channel_closed", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["mediaAvIndex"] = _avIndex,
            ["sessionGeneration"] = SessionGeneration,
            ["durationMs"] = Stopwatch.GetElapsedTime(stopStart).TotalMilliseconds
        });
        _receiveCancellation.Dispose();
        if (Interlocked.Exchange(ref _closedCallbackRaised, 1) == 0)
            _onClosed(this);
    }

    private void WriteCloseError(string phase, Exception exception) =>
        WriteDiagnostic("se_media_close_error", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["mediaAvIndex"] = _avIndex,
            ["sessionGeneration"] = SessionGeneration,
            ["phase"] = phase,
            ["exceptionType"] = exception.GetType().FullName,
            ["message"] = exception.Message.Length > 240
                ? exception.Message[..240]
                : exception.Message
        });

    private void WriteDiagnostic(
        string eventName,
        IReadOnlyDictionary<string, object?> fields)
    {
        try { _native.WriteDiagnostic(eventName, fields); }
        catch { }
    }

    public ValueTask DisposeAsync()
    {
        lock (this)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
