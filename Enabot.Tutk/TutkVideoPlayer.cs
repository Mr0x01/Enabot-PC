using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Enabot.Tutk;

internal sealed record TutkVideoFrame(
    byte[] Data,
    int ValidLength,
    bool IsKeyFrame,
    int CodecId,
    uint FrameNumber,
    long Pts100ns,
    long ReceivedTimestamp,
    int SessionId,
    int SessionGeneration);

internal sealed record TutkVideoReceiveStats(
    double IntervalSeconds,
    long ReceivedBytes,
    long ReceivedFrames,
    long DroppedFrames)
{
    public double ReceiveMbps => IntervalSeconds <= 0
        ? 0
        : ReceivedBytes * 8d / IntervalSeconds / 1_000_000d;

    public double ReceiveFps => IntervalSeconds <= 0
        ? 0
        : ReceivedFrames / IntervalSeconds;
}

internal sealed partial class TutkVideoPlayer : IDisposable
{
    private const int CodecH264 = 78;
    private const int CodecH265 = 80;
    private const int StartVideoIoCtrlType = 511;
    private const int SeTakePhotoIoCtrlType = 39169;
    private const int SeStartRecordingIoCtrlType = 39170;
    private const int SeStopRecordingIoCtrlType = 39171;
    private const int SeMediaChannelOpenIoCtrlType = 39248;
    private const int SeMediaChannel = 4;
    private const int AvBufferUsageSampleIntervalMilliseconds = 1000;
    private const int DefaultCameraIndex = 0;

    private readonly TutkNativeApi _native;
    private readonly ITutkSettings _settings;
    private readonly TutkConnectionOptions _options;
    private static int s_nextSessionGeneration;
    private CancellationTokenSource? _receiveCancellation;
    private Task? _receiveTask;
    private CancellationTokenSource? _ioCtrlCancellation;
    private Task? _ioCtrlTask;
    private TutkRdtHeartbeatSession? _rdtSession;
    private CancellationTokenSource? _bufferUsageCancellation;
    private Task? _bufferUsageTask;
    private readonly SemaphoreSlim _avSendGate = new(1, 1);
    private readonly SemaphoreSlim _seMediaOpenGate = new(1, 1);
    private int _failureRaised;
    private long _receivedFrames;
    private long _lastFrameReceivedTimestamp;
    private int _sid = -1;
    private int _avIndex = -1;
    private int _robotId = -1;
    private string _avAccount = string.Empty;
    private string _avPassword = string.Empty;
    private SeMediaSession? _seMediaSession;
    private readonly object _stateGate = new();
    private bool _startInProgress;
    private bool _started;
    private bool _disposed;
    private readonly int _sessionGeneration =
        Interlocked.Increment(ref s_nextSessionGeneration);

    public event Action<TutkVideoFrame>? FrameReceived;
    public event Action<TutkSessionInfoSnapshot>? SessionInfoAvailable;
    public event Action<TutkVideoReceiveStats>? StatsUpdated;
    public event Action<Exception>? Failed;

    // The native video control supplies cumulative decode/display counters and
    // queue depths without resetting the UI's one-second statistics window.
    public Func<TutkVideoPipelineSnapshot?>? PipelineSnapshotProvider { get; set; }

    public int SessionGeneration => _sessionGeneration;
    internal int RobotId => Volatile.Read(ref _robotId);
    internal bool SupportsSeMedia =>
        _native.AvSendFrameDataAvailable;
    internal long? IdleInputVersion
    {
        get { lock (_stateGate) return _rdtSession?.IdleInputVersion; }
    }

    public bool SupportsMovement
    {
        get
        {
            lock (_stateGate)
                return !_disposed && _started && _rdtSession is not null;
        }
    }

    public bool QueueManualControl(float ly, float rx, long inputVersion, bool singleJoystick = false)
    {
        TutkRdtHeartbeatSession? rdtSession;
        lock (_stateGate)
        {
            if (_disposed || !_started || _rdtSession is null)
                return false;
            rdtSession = _rdtSession;
        }

        return rdtSession.QueueMotionFrame(
            TutkMovementProtocol.CreateManualControlFrame(0, ly, rx, 0, singleJoystick),
            inputVersion, _sessionGeneration, isNeutral: ly == 0 && rx == 0);
    }

    public Task<bool> QueueManualControlAsync(float ly, float rx, long inputVersion, bool singleJoystick = false)
    {
        TutkRdtHeartbeatSession? rdtSession;
        lock (_stateGate)
        {
            if (_disposed || !_started || _rdtSession is null)
                return Task.FromResult(false);
            rdtSession = _rdtSession;
        }

        return rdtSession.QueueMotionFrameAsync(
            TutkMovementProtocol.CreateManualControlFrame(0, ly, rx, 0, singleJoystick),
            inputVersion, _sessionGeneration, isNeutral: ly == 0 && rx == 0);
    }

    public bool QueueMovementAction(int command, long expectedNeutralInputVersion)
    {
        TutkRdtHeartbeatSession? rdtSession;
        lock (_stateGate)
        {
            if (_disposed || !_started || _rdtSession is null)
                return false;
            rdtSession = _rdtSession;
        }

        return rdtSession.QueueActionFrame(
            TutkMovementProtocol.CreateMovementActionFrame(command),
            _sessionGeneration,
            expectedNeutralInputVersion);
    }

    public Task<bool> QueueMovementActionAsync(int command, long expectedNeutralInputVersion)
    {
        TutkRdtHeartbeatSession? rdtSession;
        lock (_stateGate)
        {
            if (_disposed || !_started || _rdtSession is null)
                return Task.FromResult(false);
            rdtSession = _rdtSession;
        }

        return rdtSession.QueueActionFrameAsync(
            TutkMovementProtocol.CreateMovementActionFrame(command),
            _sessionGeneration,
            expectedNeutralInputVersion);
    }

    public TutkVideoPlayer(
        TutkNativeApi native,
        TutkConnectionOptions options,
        ITutkSettings settings)
    {
        _native = native;
        _settings = settings;
        _options = options;
    }

    public async Task StartAsync(
        ITutkDevice robot,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(robot.Udid))
            throw new InvalidOperationException(
                "Robot list missing UDID, cannot start TUTK session. Check that robots/robot returned complete DeviceInfo. ");
        if (string.IsNullOrWhiteSpace(robot.Account) || string.IsNullOrWhiteSpace(robot.Password))
            throw new InvalidOperationException(
                "Robot list missing TUTK token identity/value (or compatible account/pwd), cannot authenticate TUTK video. ");

        lock (_stateGate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TutkVideoPlayer));
            if (_startInProgress || _started)
                throw new InvalidOperationException(
                    "One TutkVideoPlayer instance cannot start twice. ");
            _startInProgress = true;
            _robotId = robot.RobotId;
        }

        try
        {
            Interlocked.Exchange(ref _failureRaised, 0);
            await Task.Run(
                () => ConnectCore(robot, cancellationToken),
                cancellationToken);
            _receiveCancellation = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoop(_receiveCancellation.Token));
            // Android keeps a separate avRecvIOCtrl loop alive next to the frame
            // receiver. Some devices use this channel for stream state, lease
            // responses, or audio/video control notifications.
            _ioCtrlCancellation = new CancellationTokenSource();
            _ioCtrlTask = Task.Run(() => IoCtrlReceiveLoop(_ioCtrlCancellation.Token));
            StartAudioReceive();
            lock (_stateGate)
                _started = true;
        }
        finally
        {
            lock (_stateGate)
                _startInProgress = false;
        }
    }

    internal async Task<SeMediaSession> OpenSeMediaSessionAsync(
        int expectedRobotId,
        CancellationToken cancellationToken = default)
    {
        await _seMediaOpenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SeMediaSession? staleSession;
            lock (_stateGate)
                staleSession = _seMediaSession is { IsUsable: false }
                    ? _seMediaSession
                    : null;
            if (staleSession is not null)
                await staleSession.DisposeAsync().ConfigureAwait(false);

            int sid;
            int mainAvIndex;
            string account;
            string password;
            lock (_stateGate)
            {
                if (_disposed || !_started || _sid < 0 || _avIndex < 0)
                    throw new InvalidOperationException(
                        "Album requires an active TUTK video session. ");
                if (_robotId != expectedRobotId)
                    throw new InvalidOperationException(
                        "Robot changed. Reopen the album. ");
                if (!_native.AvSendFrameDataAvailable)
                    throw new NotSupportedException(
                        "This AVAPIs.dll does not export avSendFrameData, cannot use SE file channel. ");

                if (_seMediaSession is { IsUsable: true } active)
                    return active;
                sid = _sid;
                mainAvIndex = _avIndex;
                account = _avAccount;
                password = _avPassword;
            }

            _native.WriteDiagnostic("se_media_channel_open_begin",
                new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = _sessionGeneration,
                    ["sid"] = sid,
                    ["mainAvIndex"] = mainAvIndex,
                    ["robotId"] = SensitiveDataMasker.MaskRobotId(expectedRobotId),
                    ["channel"] = SeMediaChannel
                });

            var openResult = await Task.Run(
                () => SendAvIoCtrlSerialized(
                    mainAvIndex,
                    SeMediaChannelOpenIoCtrlType,
                    TutkAndroidLeaseProtocol.CreateEightZeroPayload(),
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (openResult < 0)
                throw new InvalidOperationException(
                    $"Start storage command 39248 failed: {openResult}. ");

            var fileAvIndex = await Task.Run(
                () => _native.AvClientStartEx(
                    sid,
                    account,
                    password,
                    timeoutSeconds: 10,
                    channel: SeMediaChannel,
                    resend: 1,
                    securityMode: 2,
                    authType: 1,
                    textEncoding: _options.TextEncoding,
                    streamName: "se-robot-album-channel-4"))
                .ConfigureAwait(false);
            if (fileAvIndex < 0)
            {
                _native.AvClientExit(sid, SeMediaChannel);
                throw new InvalidOperationException(
                    $"Open storage AV channel 4 failed: {fileAvIndex}. ");
            }
            if (cancellationToken.IsCancellationRequested)
            {
                _native.AvClientStop(fileAvIndex);
                _native.AvClientExit(sid, SeMediaChannel);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var session = new SeMediaSession(
                _native,
                sid,
                fileAvIndex,
                expectedRobotId,
                _sessionGeneration,
                () => IsCurrentMediaSession(expectedRobotId, sid, _sessionGeneration),
                closed => Interlocked.CompareExchange(ref _seMediaSession, null, closed));

            lock (_stateGate)
            {
                if (_disposed || !_started || _sid != sid ||
                    _robotId != expectedRobotId || _sessionGeneration != session.SessionGeneration)
                {
                    session.Dispose();
                    throw new InvalidOperationException(
                        "Video session changed while opening album. ");
                }
                _seMediaSession = session;
                session.Start();
            }

            _native.WriteDiagnostic("se_media_channel_open_end",
                new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = _sessionGeneration,
                    ["sid"] = sid,
                    ["mainAvIndex"] = mainAvIndex,
                    ["mediaAvIndex"] = fileAvIndex,
                    ["robotId"] = SensitiveDataMasker.MaskRobotId(expectedRobotId),
                    ["channel"] = SeMediaChannel,
                    ["ioCtrlResult"] = openResult
                });
            return session;
        }
        finally
        {
            _seMediaOpenGate.Release();
        }
    }

    internal async Task CloseSeMediaSessionAsync()
    {
        var session = Interlocked.Exchange(ref _seMediaSession, null);
        if (session is not null)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    private bool IsCurrentMediaSession(int robotId, int sid, int generation)
    {
        lock (_stateGate)
            return !_disposed && _started && _robotId == robotId &&
                   _sid == sid && _sessionGeneration == generation;
    }

    private void ConnectCore(
        ITutkDevice robot,
        CancellationToken cancellationToken)
    {
        _native.Initialize();
        _avAccount = robot.Account;
        _avPassword = robot.Password;
        _audioToken = robot.Password;
        cancellationToken.ThrowIfCancellationRequested();

        _sid = _native.ConnectByUid(
            robot.Udid,
            region: string.Empty,
            timeoutSeconds: 10);
        if (_sid < 0)
            throw new InvalidOperationException($"TUTK IOTC_Connect_ByUIDEx failed with code {_sid}. ");

        // Android 2.1.33 checks the newly-created IOTC session before it
        // opens the AV channel. A successful Connect_ByUIDEx return value
        // is a SID, but the session can still be in the connecting state.
        var sessionCheck = _native.WaitForSessionReady(
            _sid, timeoutSeconds: 10, cancellationToken);
        if (sessionCheck < 0)
            throw new InvalidOperationException(
                $"TUTK IOTC_Session_Check_Ex failed with code {sessionCheck}, SID: {_sid}. ");
        if (_native.LastSessionInfo is { } sessionInfo)
            SessionInfoAvailable?.Invoke(sessionInfo);

        // Check channel collisions before opening AV, but establish RDT only once
        // AV login has succeeded.
        if (_settings.RdtHeartbeatMode != "off" && _options.Channel == 1)
            throw new InvalidOperationException("RDT heartbeat uses channel 1, incompatible with AV channel 1 . Set AV channel 0 or disable RDT heartbeat.");

        _avIndex = _native.AvClientStartEx(
            _sid,
            robot.Account,
            robot.Password,
            timeoutSeconds: _options.TimeoutSeconds,
            channel: _options.Channel,
            resend: _options.Resend,
            securityMode: _options.SecurityMode,
            authType: _options.AuthType,
            textEncoding: _options.TextEncoding,
            streamName: "video");
        if (_avIndex < 0)
            throw new InvalidOperationException($"TUTK avClientStartEx failed with code {_avIndex}. ");

        if (_settings.RdtHeartbeatMode != "off")
        {
            _rdtSession = new TutkRdtHeartbeatSession(
                _native.GetRdtApi(), _sid, _sessionGeneration,
                _settings.RdtHeartbeatMode == "heartbeat",
                _native.WriteDiagnostic, ReportFailure);
        }
        else
            _native.WriteDiagnostic("rdt_disabled", new Dictionary<string, object?>
            {
                ["sid"] = _sid, ["sessionGeneration"] = _sessionGeneration
            });


        // Configure and monitor the SDK receive buffer before any AV IoCtrl is
        // sent. The APIs are optional because older TUTK DLLs may not export
        // them; the native wrapper records that fact without failing startup.
        _native.ConfigureAvBuffers(
            _sessionGeneration,
            _sid,
            _avIndex,
            _settings.AvBufferBytes);
        StartAvBufferUsageMonitor();

        var startResult = SendAvIoCtrlSerialized(
            _avIndex, StartVideoIoCtrlType, BuildStandardVideoStartPayload(DefaultCameraIndex), cancellationToken);
        if (startResult < 0)
            throw new InvalidOperationException($"TUTK video start failed with code {startResult}.");
    }

    private int SendAvIoCtrlSerialized(
        int avIndex,
        int ioCtrlType,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        _avSendGate.Wait(cancellationToken);
        try
        {
            return _native.AvSendIoCtrl(avIndex, ioCtrlType, payload);
        }
        finally
        {
            _avSendGate.Release();
        }
    }

    internal Task<int> SendSeCaptureCommandAsync(
        string operationId,
        DateTimeOffset operationCreatedAtUtc,
        int robotId,
        int expectedGeneration,
        SeCaptureDeviceCommand command)
    {
        var ioCtrlType = command switch
        {
            SeCaptureDeviceCommand.TakePhoto => SeTakePhotoIoCtrlType,
            SeCaptureDeviceCommand.StartRecording => SeStartRecordingIoCtrlType,
            SeCaptureDeviceCommand.StopRecording => SeStopRecordingIoCtrlType,
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };

        // avSendIOCtrl is synchronous. Run it away from the UI, and share the
        // same gate used by AV startup.
        return Task.Run(() =>
        {
            var callStart = Stopwatch.GetTimestamp();
            var sid = -1;
            var avIndex = -1;
            int? nativeResult = null;
            string? error = null;
            var gateAcquired = false;
            try
            {
                _avSendGate.Wait();
                gateAcquired = true;
                lock (_stateGate)
                {
                    if (_disposed || !_started || _sid < 0 || _avIndex < 0)
                        throw new InvalidOperationException("TUTK AV session not ready.");
                    if (expectedGeneration != _sessionGeneration)
                        throw new InvalidOperationException("TUTK Session changed. Capture canceled.");
                    if (robotId != _robotId)
                        throw new InvalidOperationException("Capture robot ID does not match current AV session.");

                    sid = _sid;
                    avIndex = _avIndex;
                    // Android c1.b.B(0): exactly eight zero bytes.
                    nativeResult = _native.AvSendIoCtrl(avIndex, ioCtrlType, new byte[8]);
                }

                return nativeResult.Value;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                throw;
            }
            finally
            {
                if (gateAcquired)
                    _avSendGate.Release();

                try
                {
                    _native.WriteDiagnostic("se_capture_command_submit", new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["operationCreatedAtUtc"] = operationCreatedAtUtc,
                        ["robotId"] = SensitiveDataMasker.MaskRobotId(robotId),
                        ["sessionGeneration"] = expectedGeneration,
                        ["sid"] = sid,
                        ["avIndex"] = avIndex,
                        ["command"] = command.ToString(),
                        ["ioCtrlType"] = ioCtrlType,
                        ["payloadLength"] = 8,
                        ["result"] = nativeResult,
                        ["error"] = error,
                        ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds,
                        ["resultMeaning"] = "SDK submission only; device acknowledgement and file persistence are unverified"
                    });
                }
                catch { }
            }
        });
    }

    private void StartAvBufferUsageMonitor()
    {
        if (!_native.AvClientRecvBufUsageRateAvailable)
        {
            _native.WriteDiagnostic("av_buffer_usage", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = _sessionGeneration,
                ["sid"] = _sid,
                ["avIndex"] = _avIndex,
                ["sessionAgeMs"] = 0d,
                ["usageRate"] = null,
                ["usageRateRaw"] = "export-unavailable",
                ["receivedFrames"] = 0L,
                ["decodedFrames"] = null,
                ["displayedFrames"] = null,
                ["receiveQueueDepth"] = null,
                ["decodeQueueDepth"] = null,
                ["lastFrameAgeMs"] = null,
                ["sampleSequence"] = 0L,
                ["intervalMs"] = null,
                ["durationMs"] = 0d,
                ["exportsAvailable"] = false
            });
            return;
        }

        if (_bufferUsageTask is not null || _bufferUsageCancellation is not null)
            throw new InvalidOperationException("This TUTK already running AV buffer monitor. ");

        var cancellation = new CancellationTokenSource();
        _bufferUsageCancellation = cancellation;
        var sessionGeneration = _sessionGeneration;
        var sid = _sid;
        var avIndex = _avIndex;
        _bufferUsageTask = Task.Run(
            () => AvBufferUsageLoopAsync(
                sessionGeneration, sid, avIndex, cancellation.Token),
            CancellationToken.None);
    }

    private async Task AvBufferUsageLoopAsync(
        int sessionGeneration,
        int sid,
        int avIndex,
        CancellationToken cancellationToken)
    {
        var loopStart = Stopwatch.GetTimestamp();
        long sequence = 0;
        long previousSampleTimestamp = 0;
        var termination = "cancelled";

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentNativeAvSession(sessionGeneration, sid, avIndex))
                {
                    termination = "session-changed";
                    break;
                }

                sequence++;
                var sampleTimestamp = Stopwatch.GetTimestamp();
                var intervalMs = previousSampleTimestamp == 0
                    ? (double?)null
                    : Stopwatch.GetElapsedTime(previousSampleTimestamp).TotalMilliseconds;
                previousSampleTimestamp = sampleTimestamp;
                var callStart = Stopwatch.GetTimestamp();

                float usageRate;
                string? usageException = null;
                try
                {
                    usageRate = _native.AvClientRecvBufUsageRate(avIndex);
                }
                catch (Exception exception)
                {
                    usageRate = float.NaN;
                    usageException = DescribeException(exception);
                }

                TutkVideoPipelineSnapshot? pipeline = null;
                string? pipelineException = null;
                try
                {
                    pipeline = PipelineSnapshotProvider?.Invoke();
                }
                catch (Exception exception)
                {
                    pipelineException = DescribeException(exception);
                }

                var lastFrameAgeMs = pipeline?.LastFrameAgeMs;
                if (lastFrameAgeMs is null)
                {
                    var lastFrameTimestamp = Interlocked.Read(
                        ref _lastFrameReceivedTimestamp);
                    lastFrameAgeMs = lastFrameTimestamp == 0
                        ? null
                        : Stopwatch.GetElapsedTime(lastFrameTimestamp).TotalMilliseconds;
                }

                var durationMs = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds;
                _native.WriteDiagnostic("av_buffer_usage", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = sessionGeneration,
                    ["sid"] = sid,
                    ["avIndex"] = avIndex,
                    ["sessionAgeMs"] = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds,
                    ["usageRate"] = UsageRateForDiagnostic(usageRate),
                    ["usageRateRaw"] = usageRate.ToString("R", CultureInfo.InvariantCulture),
                    ["usageRateFinite"] = float.IsFinite(usageRate),
                    ["receivedFrames"] = Interlocked.Read(ref _receivedFrames),
                    ["decodedFrames"] = pipeline?.DecodedFrames,
                    ["displayedFrames"] = pipeline?.DisplayedFrames,
                    ["receiveQueueDepth"] = pipeline?.ReceiveQueueDepth,
                    ["decodeQueueDepth"] = pipeline?.DecodeQueueDepth,
                    ["lastFrameAgeMs"] = lastFrameAgeMs,
                    ["sampleSequence"] = sequence,
                    ["intervalMs"] = intervalMs,
                    ["durationMs"] = durationMs,
                    ["exception"] = usageException,
                    ["pipelineSnapshotException"] = pipelineException,
                    ["exportsAvailable"] = true
                });

                if (usageException is not null)
                {
                    termination = "native-exception";
                    _native.WriteDiagnostic("av_buffer_usage_error", new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = sessionGeneration,
                        ["sid"] = sid,
                        ["avIndex"] = avIndex,
                        ["sampleSequence"] = sequence,
                        ["exception"] = usageException
                    });
                    break;
                }

                await Task.Delay(
                    AvBufferUsageSampleIntervalMilliseconds,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            termination = "cancelled";
        }
        catch (Exception exception)
        {
            termination = $"exception:{exception.GetType().Name}";
            _native.WriteDiagnostic("av_buffer_usage_error", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = sessionGeneration,
                ["sid"] = sid,
                ["avIndex"] = avIndex,
                ["sampleSequence"] = sequence,
                ["exception"] = DescribeException(exception)
            });
        }
        finally
        {
            _native.WriteDiagnostic("av_buffer_usage_loop_end", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = sessionGeneration,
                ["sid"] = sid,
                ["avIndex"] = avIndex,
                ["sampleSequence"] = sequence,
                ["durationMs"] = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds,
                ["termination"] = termination
            });
        }
    }

    private static object? UsageRateForDiagnostic(float usageRate)
    {
        if (float.IsNaN(usageRate))
            return "NaN";
        if (float.IsPositiveInfinity(usageRate))
            return "Infinity";
        if (float.IsNegativeInfinity(usageRate))
            return "-Infinity";
        return usageRate;
    }

    private static string DescribeException(Exception exception)
    {
        var message = exception.Message ?? string.Empty;
        return message.Length > 240
            ? $"{exception.GetType().Name}:{message[..240]}"
            : $"{exception.GetType().Name}:{message}";
    }

    private bool IsCurrentNativeAvSession(int sessionGeneration, int sid, int avIndex) =>
        !_disposed &&
        sessionGeneration == _sessionGeneration &&
        sid == Volatile.Read(ref _sid) &&
        avIndex == Volatile.Read(ref _avIndex);

    private static byte[] BuildStandardVideoStartPayload(int cameraIndex)
    {
        // IOTYPE_USER_IPCAM_START (0x01FF) carries
        // SMsgAVIoctrlAVStream: uint32 camera index + four reserved bytes.
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), cameraIndex);
        return payload;
    }

    private void ReceiveLoop(CancellationToken cancellationToken)
    {
        const int FrameBufferCapacity = 5 * 1024 * 1024;
        const int FrameInfoCapacity = 64;
        var frameBuffer = new byte[FrameBufferCapacity];
        var frameInfo = new byte[FrameInfoCapacity];
        var outBufSize = new int[1];
        var outFrameSize = new int[1];
        var outFrameInfoSize = new int[1];
        var frameNumber = new uint[1];
        var receiveStart = Stopwatch.GetTimestamp();
        long receiveCalls = 0;
        long frameCount = 0;
        long droppedFrameCount = 0;
        var intervalStart = Stopwatch.GetTimestamp();
        long intervalBytes = 0;
        long intervalFrames = 0;
        long intervalDroppedFrames = 0;
        uint? firstFrameNumber = null;
        uint? lastFrameNumber = null;
        long frameNumberGaps = 0;
        var needKeyFrame = false;
        var termination = "cancelled";

        _native.WriteDiagnostic("video_receive_begin", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["avIndex"] = _avIndex,
            ["channel"] = _options.Channel,
            ["frameDataCapacity"] = frameBuffer.Length,
            ["frameInfoCapacity"] = frameInfo.Length
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Do not let values from a previous frame make an error
                // result look like a valid frame.
                receiveCalls++;
                outBufSize[0] = 0;
                outFrameSize[0] = 0;
                outFrameInfoSize[0] = 0;
                frameNumber[0] = 0;
                var result = _native.AvRecvFrameData2(
                    _avIndex, frameBuffer, frameBuffer.Length, outBufSize,
                    outFrameSize, frameInfo, frameInfo.Length,
                    outFrameInfoSize, frameNumber);

                if (result < 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        termination = "cancelled-during-native-receive";
                        break;
                    }

                    if (result == -20012)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    if (result is -20013 or -20014)
                    {
                        // A lost or incomplete frame means the next usable
                        // frame must be an I-frame before it is sent to the
                        // decoder.
                        droppedFrameCount++;
                        intervalDroppedFrames++;
                        needKeyFrame = true;
                        PublishReceiveStatsIfDue(
                            ref intervalStart,
                            ref intervalBytes,
                            ref intervalFrames,
                            ref intervalDroppedFrames);
                        Thread.Sleep(1);
                        continue;
                    }

                    if (result == -20015)
                    {
                        termination = "remote-session-closed";
                        ReportFailure(new InvalidOperationException(
                            "TUTK Peer closed AV session (-20015). "));
                        break;
                    }

                    if (result == -20016)
                    {
                        termination = "remote-timeout-disconnect";
                        ReportFailure(new InvalidOperationException(
                            "TUTK Peer timed out AV session (-20016). "));
                        break;
                    }

                    termination = $"native-error:{result}";
                    throw new InvalidOperationException(
                        $"TUTK avRecvFrameData2 failed with code {result}. ");
                }

                // The native return value is the actual frame byte count.
                // outBufSize/outFrameSize are auxiliary output values and
                // must not replace it when they contain a stale/expected size.
                var length = result;
                if (length <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }
                if (length > frameBuffer.Length)
                {
                    termination = $"frame-too-large:{length}";
                    throw new InvalidOperationException(
                        $"TUTK Frame size {length} exceeds buffer {frameBuffer.Length}. ");
                }
                if (outFrameInfoSize[0] < 3)
                {
                    droppedFrameCount++;
                    intervalDroppedFrames++;
                    PublishReceiveStatsIfDue(
                        ref intervalStart,
                        ref intervalBytes,
                        ref intervalFrames,
                        ref intervalDroppedFrames);
                    continue;
                }

                var codecId = frameInfo[0] | (frameInfo[1] << 8);
                var flags = frameInfo[2];
                var isKeyFrame = (flags & 1) != 0;
                var currentFrameNumber = frameNumber[0];
                if (firstFrameNumber is null)
                    firstFrameNumber = currentFrameNumber;
                if (lastFrameNumber is { } previousFrameNumber)
                {
                    var delta = unchecked(currentFrameNumber - previousFrameNumber);
                    if (delta > 1 && delta < 0x80000000)
                        frameNumberGaps += delta - 1;
                }
                lastFrameNumber = currentFrameNumber;
                if (needKeyFrame && !isKeyFrame)
                {
                    droppedFrameCount++;
                    intervalDroppedFrames++;
                    PublishReceiveStatsIfDue(
                        ref intervalStart,
                        ref intervalBytes,
                        ref intervalFrames,
                        ref intervalDroppedFrames);
                    continue;
                }
                if (isKeyFrame)
                    needKeyFrame = false;

                if (codecId is not (CodecH264 or CodecH265))
                {
                    _native.WriteDiagnostic("video_frame_rejected", new Dictionary<string, object?>
                    {
                        ["sid"] = _sid,
                        ["avIndex"] = _avIndex,
                        ["resultBytes"] = length,
                        ["frameInfoBytes"] = outFrameInfoSize[0],
                        ["codecId"] = codecId,
                        ["flags"] = flags,
                        ["frameNumber"] = frameNumber[0]
                    });
                    continue;
                }

                var data = new byte[length];
                Buffer.BlockCopy(frameBuffer, 0, data, 0, length);
                frameCount++;
                Interlocked.Increment(ref _receivedFrames);
                Interlocked.Exchange(
                    ref _lastFrameReceivedTimestamp,
                    Stopwatch.GetTimestamp());
                if (frameCount == 1)
                {
                    _native.WriteDiagnostic("video_first_frame", new Dictionary<string, object?>
                    {
                        ["sid"] = _sid,
                        ["avIndex"] = _avIndex,
                        ["codecId"] = codecId,
                        ["keyFrame"] = isKeyFrame,
                        ["resultBytes"] = length,
                        ["frameInfoBytes"] = outFrameInfoSize[0],
                        ["frameNumber"] = frameNumber[0],
                        ["durationMs"] = Stopwatch.GetElapsedTime(receiveStart).TotalMilliseconds
                    });
                }
                intervalBytes += length;
                intervalFrames++;
                PublishReceiveStatsIfDue(
                    ref intervalStart,
                    ref intervalBytes,
                    ref intervalFrames,
                    ref intervalDroppedFrames);
                FrameReceived?.Invoke(new TutkVideoFrame(
                    data,
                    length,
                    isKeyFrame,
                    codecId,
                    currentFrameNumber,
                    Pts100nsFromFrameNumber(currentFrameNumber, firstFrameNumber),
                    Stopwatch.GetTimestamp(),
                    _sid,
                    _sessionGeneration));
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            termination = $"exception:{exception.GetType().Name}";
            ReportFailure(exception);
        }
        finally
        {
            _native.WriteDiagnostic("video_receive_end", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["avIndex"] = _avIndex,
                ["channel"] = _options.Channel,
                ["termination"] = cancellationToken.IsCancellationRequested
                    ? "cancelled"
                    : termination,
                ["receiveCalls"] = receiveCalls,
                ["frameCount"] = frameCount,
                ["droppedFrameCount"] = droppedFrameCount,
                ["frameNumberGaps"] = frameNumberGaps,
                ["durationMs"] = Stopwatch.GetElapsedTime(receiveStart).TotalMilliseconds
            });
        }
    }

    private void IoCtrlReceiveLoop(CancellationToken cancellationToken)
    {
        const int IoCtrlBufferCapacity = 1024;
        var buffer = new byte[IoCtrlBufferCapacity];
        var ioCtrlType = new int[1];
        var receiveStart = Stopwatch.GetTimestamp();
        long receiveCalls = 0;
        long receivedMessages = 0;
        long receivedBytes = 0;
        var termination = "cancelled";

        _native.WriteDiagnostic("av_io_ctrl_receive_begin", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["avIndex"] = _avIndex,
            ["channel"] = _options.Channel,
            ["bufferCapacity"] = buffer.Length,
            ["timeoutSeconds"] = 0
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ioCtrlType[0] = 0;
                receiveCalls++;
                var callStart = Stopwatch.GetTimestamp();
                var result = _native.AvRecvIoCtrl(
                    _avIndex, ioCtrlType, buffer, timeoutSeconds: 0);
                var callDurationMs = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds;

                if (cancellationToken.IsCancellationRequested)
                {
                    termination = "cancelled-during-native-receive";
                    break;
                }

                if (result >= 0)
                {
                    receivedMessages++;
                    receivedBytes += result;

                    if (result == 0)
                        Thread.Sleep(5);
                    continue;
                }

                // Android retries these non-terminal receive results after a
                // short delay. A zero timeout is intentionally used to match
                // the APK and avoid making Dispose depend on a long native
                // receive timeout.
                if (result is -20011 or -20012)
                {
                    Thread.Sleep(100);
                    continue;
                }

                termination = $"native-error:{result}";
                ReportFailure(new InvalidOperationException(
                    $"TUTK avRecvIOCtrl failed with code {result}, control type: {ioCtrlType[0]}. "));
                break;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            termination = $"exception:{exception.GetType().Name}";
            ReportFailure(exception);
        }
        finally
        {
            _native.WriteDiagnostic("av_io_ctrl_receive_end", new Dictionary<string, object?>
            {
                ["sid"] = _sid,
                ["avIndex"] = _avIndex,
                ["channel"] = _options.Channel,
                ["termination"] = cancellationToken.IsCancellationRequested
                    ? "cancelled"
                    : termination,
                ["receiveCalls"] = receiveCalls,
                ["receivedMessages"] = receivedMessages,
                ["receivedBytes"] = receivedBytes,
                ["durationMs"] = Stopwatch.GetElapsedTime(receiveStart).TotalMilliseconds
            });
        }
    }

    private void ReportFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _failureRaised, 1) == 0)
            Failed?.Invoke(exception);
    }

    private static long Pts100nsFromFrameNumber(
        uint frameNumber,
        uint? firstFrameNumber)
    {
        if (firstFrameNumber is null)
            return 0;

        var offset = unchecked((uint)(frameNumber - firstFrameNumber.Value));
        return (long)Math.Round(offset * (10_000_000d / 30d));
    }

    private void PublishReceiveStatsIfDue(
        ref long intervalStart,
        ref long intervalBytes,
        ref long intervalFrames,
        ref long intervalDroppedFrames)
    {
        var elapsedSeconds = Stopwatch.GetElapsedTime(intervalStart).TotalSeconds;
        if (elapsedSeconds < 1 || (intervalBytes == 0 && intervalFrames == 0 && intervalDroppedFrames == 0))
            return;

        _native.WriteDiagnostic("video_receive_stats", new Dictionary<string, object?>
        {
            ["sid"] = _sid,
            ["avIndex"] = _avIndex,
            ["intervalSeconds"] = elapsedSeconds,
            ["receivedBytes"] = intervalBytes,
            ["receivedFrames"] = intervalFrames,
            ["droppedFrames"] = intervalDroppedFrames,
            ["receiveMbps"] = intervalBytes * 8d / elapsedSeconds / 1_000_000d,
            ["receiveFps"] = intervalFrames / elapsedSeconds
        });
        StatsUpdated?.Invoke(new TutkVideoReceiveStats(
            elapsedSeconds,
            intervalBytes,
            intervalFrames,
            intervalDroppedFrames));
        intervalStart = Stopwatch.GetTimestamp();
        intervalBytes = 0;
        intervalFrames = 0;
        intervalDroppedFrames = 0;
    }

    private void StopAvBufferUsageMonitor()
    {
        var cancellation = Interlocked.Exchange(
            ref _bufferUsageCancellation, null);
        cancellation?.Cancel();
        var task = Interlocked.Exchange(ref _bufferUsageTask, null);
        try
        {
            task?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // The sampler already records its own failure. Cleanup must still
            // continue so that the AV channel can be closed safely.
        }
        finally
        {
            cancellation?.Dispose();
        }
    }



    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
        }
        _seMediaOpenGate.Wait();
        try
        {
            var mediaSession = Interlocked.Exchange(ref _seMediaSession, null);
            if (mediaSession is not null)
                TryTeardown("se_media_channel_close",
                    () => mediaSession.DisposeAsync().AsTask().GetAwaiter().GetResult());
        }
        finally
        {
            _seMediaOpenGate.Release();
        }
        TryTeardown("audio_stop", StopAudio);

        // Abort wakes blocked RDT I/O and releases the RDT index. Join both
        // managed workers before closing the owning IOTC SID; do not Destroy
        // the already-released RDT index afterwards.
        var rdtSession = Interlocked.Exchange(ref _rdtSession, null);
        if (rdtSession is not null) TryTeardown("rdt_close", rdtSession.Dispose);

        // Cancel all consumers before waking the IOCTRL receiver. No task is
        // allowed to touch the SID/AV index after the close sequence begins.
        TryTeardown("receive_cancel", () => _receiveCancellation?.Cancel());
        TryTeardown("ioctrl_cancel", () => _ioCtrlCancellation?.Cancel());
        TryTeardown("buffer_monitor_cancel", () => _bufferUsageCancellation?.Cancel());

        if (_avIndex >= 0)
        {
            var avIndex = _avIndex;
            TryTeardown("av_ioctrl_exit", () => _native.AvSendIoCtrlExit(avIndex));
        }

        TryTeardown("buffer_monitor_stop", StopAvBufferUsageMonitor);
        WaitForBackgroundTask(_receiveTask);
        WaitForBackgroundTask(_ioCtrlTask);
        TryTeardown("receive_cancellation_dispose", () => _receiveCancellation?.Dispose());
        TryTeardown("ioctrl_cancellation_dispose", () => _ioCtrlCancellation?.Dispose());
        _receiveCancellation = null;
        _ioCtrlCancellation = null;

        if (_avIndex >= 0)
        {
            // Clean the AV receive buffer while the index is still valid,
            // then stop the established AV client. avClientExit is reserved
            // for aborting an incomplete avClientStartEx and is not called
            // after a valid avIndex has been obtained.
            var avIndex = _avIndex;
            TryTeardown("av_client_clean_buffer", () => _native.AvClientCleanBuf(avIndex));
            TryTeardown("av_client_stop", () => _native.AvClientStop(avIndex));
            _avIndex = -1;
        }

        if (_sid >= 0)
        {
            var sid = _sid;
            try
            {
                var result = _native.ConnectStopBySid(sid);
                WriteTeardownDiagnostic("iotc_connect_stop", result, null);
            }
            catch (Exception exception) { WriteTeardownDiagnostic("iotc_connect_stop", null, exception); }
            TryTeardown("iotc_session_close", () => _native.SessionClose(sid));
            _sid = -1;
        }

        _avAccount = string.Empty;
        _avPassword = string.Empty;

        TryTeardown("av_send_gate_dispose", _avSendGate.Dispose);
    }

    private void TryTeardown(string phase, Action operation)
    {
        try
        {
            operation();
            WriteTeardownDiagnostic(phase, 0, null);
        }
        catch (Exception exception)
        {
            WriteTeardownDiagnostic(phase, null, exception);
        }
    }

    private void WriteTeardownDiagnostic(string phase, int? result, Exception? error)
    {
        try
        {
            var fields = new Dictionary<string, object?>
            {
                ["sessionGeneration"] = _sessionGeneration,
                ["sid"] = _sid,
                ["avIndex"] = _avIndex,
                ["phase"] = phase,
                ["result"] = result
            };
            if (error is not null)
            {
                fields["exceptionType"] = error.GetType().FullName;
                fields["message"] = error.Message.Length > 240 ? error.Message[..240] : error.Message;
            }
            _native.WriteDiagnostic("session_teardown", fields);
        }
        catch { /* Cleanup diagnostics must never interrupt teardown. */ }
    }

    private static void WaitForBackgroundTask(Task? task)
    {
        try
        {
            task?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // The worker logs its own exception; cleanup must still continue.
        }
    }
}

internal sealed partial class TutkNativeApi : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcInitialize2Delegate(int mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcDeInitializeDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TutkSetLicenseKeyDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string licenseKey);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TutkSetRegionCodeDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string region);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcSetLogPathDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string path,
        int level);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcGetSessionIdDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint NativeVersionStringDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeVersionNumberDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcSessionCheckExDelegate(int sid, nint sessionInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcConnectByUidExDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string uid,
        int sessionId,
        ref IotcConnectInput input);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcConnectStopBySidDelegate(int sid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IotcSessionCloseDelegate(int sid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IotcSessionChannelOffDelegate(int sid, int channel);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvInitializeDelegate(int mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvDeInitializeDelegate();

    // IOTCConnectInput layout used by IOTCAPIs.dll 4.3.7.1.
    // The 4.3.7.1 Windows ABI is not the short 28-byte layout seen in some
    // older TUTK headers: cb must be 0x9c and data_transmit_mode is present.
    private const int IotcAuthKeyLength = 8;
    private const int IotcDeviceRegionLength = 129;
    private const int IotcConnectInputSize = 0x9c;
    private const int IotcSessionInfoBufferSize = 256;
    // This SDK accepts the current complete st_SInfoEx layout (0xa0) and
    // an older compatibility layout (0x5c). Use the complete version.
    private const int IotcSessionInfoExSize = 0xa0;
    private const string DefaultCnRegion = "cn";


    [StructLayout(LayoutKind.Sequential)]
    private struct IotcConnectInput
    {
        public int cb;
        public int authentication_type;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = IotcAuthKeyLength,
            ArraySubType = UnmanagedType.U1)]
        public byte[] auth_key;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = IotcDeviceRegionLength,
            ArraySubType = UnmanagedType.U1)]
        public byte[] device_region;
        public int timeout;
        public int data_transmit_mode;
    }


    [StructLayout(LayoutKind.Sequential)]
    private struct AvClientStartInConfig
    {
        public int cb;
        public int iotc_session_id;
        public int iotc_channel_id;
        public int timeout_sec;
        public nint account_or_identity;
        public nint password_or_token;
        public int resend;
        public int security_mode;
        public int auth_type;
        public int sync_recv_data;
        public nint dtls_cipher_suites;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AvClientStartOutConfig
    {
        public int cb;
        public int server_type;
        public int resend;
        public int two_way_streaming;
        public int sync_recv_data;
        public int security_mode;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvClientStartExDelegate(
        ref AvClientStartInConfig input,
        ref AvClientStartOutConfig output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvSendIoCtrlDelegate(
        int avIndex, int ioCtrlType, nint data, int dataSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvSendFrameDataDelegate(
        int avIndex, nint data, int dataSize, nint frameInfo, int frameInfoSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvClientStopDelegate(int avIndex);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvClientExitDelegate(int sid, int channel);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvClientCleanBufDelegate(int avIndex);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvSendIoCtrlExitDelegate(int avIndex);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvClientSetMaxBufSizeDelegate(int maxSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvClientSetRecvBufMaxSizeDelegate(int avIndex, int maxSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate float AvClientRecvBufUsageRateDelegate(int avIndex);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvRecvFrameData2Delegate(
        int avIndex,
        [Out] byte[] frameData,
        int frameDataSize,
        [Out] int[] frameSize,
        [Out] int[] frameInfoSize,
        [Out] byte[] frameInfo,
        int frameInfoSizeCapacity,
        [Out] int[] frameInfoActualSize,
        [Out] uint[] frameNumber);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvRecvIoCtrlDelegate(
        int avIndex,
        [Out] int[] ioCtrlType,
        [Out] byte[] data,
        int dataSize,
        uint timeoutSeconds);

    private readonly nint _iotcHandle;
    private readonly nint _avHandle;
    private readonly IotcInitialize2Delegate _iotcInitialize2;
    private readonly IotcDeInitializeDelegate _iotcDeInitialize;
    private readonly TutkSetLicenseKeyDelegate _setLicenseKey;
    private readonly TutkSetRegionCodeDelegate _setRegionCode;
    private readonly IotcSetLogPathDelegate? _iotcSetLogPath;
    private readonly IotcGetSessionIdDelegate _getSessionId;
    private readonly NativeVersionStringDelegate? _iotcGetVersionString;
    private readonly IotcSessionCheckExDelegate _sessionCheckEx;
    private readonly IotcConnectByUidExDelegate _connectByUidEx;
    private readonly IotcConnectStopBySidDelegate _connectStopBySid;
    private readonly IotcSessionCloseDelegate _sessionClose;
    private readonly IotcSessionChannelOffDelegate? _sessionChannelOff;
    private readonly AvInitializeDelegate _avInitialize;
    private readonly AvDeInitializeDelegate _avDeInitialize;
    private readonly NativeVersionStringDelegate? _avGetVersionString;
    private readonly NativeVersionNumberDelegate? _avGetVersion;
    private readonly AvClientStartExDelegate _avClientStartEx;
    private readonly AvSendIoCtrlDelegate _avSendIoCtrl;
    private readonly AvSendFrameDataDelegate? _avSendFrameData;
    private readonly AvClientStopDelegate _avClientStop;
    private readonly AvClientExitDelegate? _avClientExit;
    private readonly AvClientCleanBufDelegate _avClientCleanBuf;
    private readonly AvSendIoCtrlExitDelegate? _avSendIoCtrlExit;
    private readonly AvClientSetMaxBufSizeDelegate? _avClientSetMaxBufSize;
    private readonly AvClientSetRecvBufMaxSizeDelegate? _avClientSetRecvBufMaxSize;
    private readonly AvClientRecvBufUsageRateDelegate? _avClientRecvBufUsageRate;
    private readonly AvRecvFrameData2Delegate _avRecvFrameData2;
    private readonly AvRecvIoCtrlDelegate _avRecvIoCtrl;
    private readonly TutkDiagnosticLog _diagnosticLog;
    private readonly ITutkSettings _settings;
    private bool _initialized;
    private bool _disposed;
    private TutkRdtNativeApi? _rdtApi;
    private readonly object _rdtGate = new();

    public TutkRdtNativeApi GetRdtApi()
    {
        lock (_rdtGate)
            return _rdtApi ??= new TutkRdtNativeApi(
                _settings.TutkDirectory, WriteDiagnostic);
    }

    public TutkSessionInfoSnapshot? LastSessionInfo { get; private set; }



    private TutkNativeApi(nint iotcHandle, nint avHandle, ITutkSettings settings)
    {
        _settings = settings;
        _diagnosticLog = new TutkDiagnosticLog(_settings.DiagnosticLogPath);
        _iotcHandle = iotcHandle;
        _avHandle = avHandle;
        _iotcInitialize2 = Resolve<IotcInitialize2Delegate>(_iotcHandle, "IOTC_Initialize2");
        _iotcDeInitialize = Resolve<IotcDeInitializeDelegate>(_iotcHandle, "IOTC_DeInitialize");
        _setLicenseKey = Resolve<TutkSetLicenseKeyDelegate>(
            _iotcHandle, "TUTK_SDK_Set_License_Key");
        _setRegionCode = Resolve<TutkSetRegionCodeDelegate>(
            _iotcHandle, "TUTK_SDK_Set_Region_Code");
        _iotcSetLogPath = ResolveOptional<IotcSetLogPathDelegate>(
            _iotcHandle, "IOTC_Set_Log_Path");
        _getSessionId = Resolve<IotcGetSessionIdDelegate>(
            _iotcHandle, "IOTC_Get_SessionID");
        _iotcGetVersionString = ResolveOptional<NativeVersionStringDelegate>(
            _iotcHandle, "IOTC_Get_Version_String");
        _sessionCheckEx = Resolve<IotcSessionCheckExDelegate>(
            _iotcHandle, "IOTC_Session_Check_Ex");
        _connectByUidEx = Resolve<IotcConnectByUidExDelegate>(
            _iotcHandle, "IOTC_Connect_ByUIDEx");
        _connectStopBySid = Resolve<IotcConnectStopBySidDelegate>(_iotcHandle, "IOTC_Connect_Stop_BySID");
        _sessionClose = Resolve<IotcSessionCloseDelegate>(_iotcHandle, "IOTC_Session_Close");
        _sessionChannelOff = ResolveOptional<IotcSessionChannelOffDelegate>(
            _iotcHandle, "IOTC_Session_Channel_OFF");
        _avInitialize = Resolve<AvInitializeDelegate>(_avHandle, "avInitialize");
        _avDeInitialize = Resolve<AvDeInitializeDelegate>(_avHandle, "avDeInitialize");
        _avGetVersionString = ResolveOptional<NativeVersionStringDelegate>(
            _avHandle, "avGetAVApiVersionString");
        _avGetVersion = ResolveOptional<NativeVersionNumberDelegate>(
            _avHandle, "avGetAVApiVer");
        _avClientStartEx = Resolve<AvClientStartExDelegate>(_avHandle, "avClientStartEx");
        _avSendIoCtrl = Resolve<AvSendIoCtrlDelegate>(_avHandle, "avSendIOCtrl");
        _avSendFrameData = ResolveOptional<AvSendFrameDataDelegate>(
            _avHandle, "avSendFrameData");
        _avClientStop = Resolve<AvClientStopDelegate>(_avHandle, "avClientStop");
        _avClientExit = ResolveOptional<AvClientExitDelegate>(_avHandle, "avClientExit");
        _avClientCleanBuf = Resolve<AvClientCleanBufDelegate>(_avHandle, "avClientCleanBuf");
        _avSendIoCtrlExit = ResolveOptional<AvSendIoCtrlExitDelegate>(
            _avHandle, "avSendIOCtrlExit");
        _avClientSetMaxBufSize = ResolveOptional<AvClientSetMaxBufSizeDelegate>(
            _avHandle, "avClientSetMaxBufSize");
        _avClientSetRecvBufMaxSize = ResolveOptional<AvClientSetRecvBufMaxSizeDelegate>(
            _avHandle, "avClientSetRecvBufMaxSize");
        _avClientRecvBufUsageRate = ResolveOptional<AvClientRecvBufUsageRateDelegate>(
            _avHandle, "avClientRecvBufUsageRate");
        _avRecvFrameData2 = Resolve<AvRecvFrameData2Delegate>(_avHandle, "avRecvFrameData2");
        _avRecvIoCtrl = Resolve<AvRecvIoCtrlDelegate>(_avHandle, "avRecvIOCtrl");
    }

    public static TutkNativeApi Load(ITutkSettings settings)
    {
        var directory = settings.TutkDirectory;
        var iotcPath = ResolveLibraryPath(directory, "IOTCAPIs.dll");
        if (!File.Exists(iotcPath))
            iotcPath = ResolveLibraryPath(directory, "IOTCAPIsT.dll");
        var avPath = ResolveLibraryPath(directory, "AVAPIs.dll");
        if (!File.Exists(avPath))
            avPath = ResolveLibraryPath(directory, "AVAPIsT.dll");
        nint iotcHandle = 0;
        nint avHandle = 0;

        try
        {
            if (!File.Exists(iotcPath))
                throw new FileNotFoundException("IOTCAPIs.dll not found.", iotcPath);
            if (!File.Exists(avPath))
                throw new FileNotFoundException("AVAPIs.dll not found.", avPath);

            // Use absolute paths. Loading only by file name depends on the
            // process working directory, which is not guaranteed to be bin.
            iotcHandle = NativeDependencies.Load(iotcPath);
            avHandle = NativeDependencies.Load(avPath);
            var api = new TutkNativeApi(iotcHandle, avHandle, settings);
            api.Log("sdk_loaded", new Dictionary<string, object?>
            {
                ["processArchitecture"] = Environment.Is64BitProcess ? "x64" : "x86",
                ["pointerSize"] = IntPtr.Size,
                ["iotcPath"] = iotcPath,
                ["iotcBytes"] = new FileInfo(iotcPath).Length,
                ["avPath"] = avPath,
                ["avBytes"] = new FileInfo(avPath).Length,
                ["diagnosticLog"] = api.DiagnosticLogPath
            });
            return api;
        }


        catch (Exception exception)
        {
            if (avHandle != 0) NativeLibrary.Free(avHandle);
            if (iotcHandle != 0) NativeLibrary.Free(iotcHandle);
            throw new InvalidOperationException(
                $"Could not load the x64 TUTK libraries from {Path.GetDirectoryName(iotcPath)}. {exception.Message}",
                exception);
        }
    }

    public void Initialize()
    {
        if (_initialized) return;

        Log("initialize_begin", new Dictionary<string, object?>
        {
            ["processArchitecture"] = Environment.Is64BitProcess ? "x64" : "x86",
            ["pointerSize"] = IntPtr.Size,
            ["callingConvention"] = "cdecl",
            ["licenseSource"] = string.IsNullOrWhiteSpace(_settings.TutkLicense)
                ? "missing"
                : "settings",
            ["regionCode"] = IsRegionDisabled(_settings.TutkRegionCode)
                ? "disabled"
                : _settings.TutkRegionCode,
            ["nativeLogPath"] = string.IsNullOrWhiteSpace(_settings.NativeLogPath)
                ? null
                : _settings.NativeLogPath,
            ["initUdpPort"] = _settings.TutkInitUdpPort,
            ["avMaxChannels"] = _settings.TutkAvMaxChannels
        });
        LogAbiLayouts();

        var licenseKey = _settings.TutkLicense;
        if (string.IsNullOrWhiteSpace(licenseKey))
            throw new InvalidOperationException("In Settings, enter license_key.");

        var licenseResult = _setLicenseKey(licenseKey);
        if (licenseResult < 0 && licenseResult != -1001)
            throw new InvalidOperationException(
                $"TUTK_SDK_Set_License_Key failed, code: {licenseResult}.");

        int? regionResult = null;
        if (!IsRegionDisabled(_settings.TutkRegionCode))
        {
            regionResult = _setRegionCode(_settings.TutkRegionCode);
            if (regionResult < 0 && regionResult != -1001)
                throw new InvalidOperationException(
                    $"TUTK_SDK_Set_Region_Code failed, code: {regionResult}.");
        }

        int? nativeLogPathResult = null;
        if (!string.IsNullOrWhiteSpace(_settings.NativeLogPath))
        {
            if (_iotcSetLogPath is null)
            {
                Log("iotc_native_log_path", new Dictionary<string, object?>
                {
                    ["configured"] = true,
                    ["exportsAvailable"] = false,
                    ["result"] = null,
                    ["path"] = _settings.NativeLogPath
                });
            }
            else
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_settings.NativeLogPath)!);
                    nativeLogPathResult = _iotcSetLogPath(_settings.NativeLogPath, 0);
                    Log("iotc_native_log_path", new Dictionary<string, object?>
                    {
                        ["configured"] = true,
                        ["exportsAvailable"] = true,
                        ["result"] = nativeLogPathResult,
                        ["path"] = _settings.NativeLogPath
                    });
                }
                catch (Exception exception)
                {
                    Log("iotc_native_log_path", new Dictionary<string, object?>
                    {
                        ["configured"] = true,
                        ["exportsAvailable"] = true,
                        ["result"] = null,
                        ["path"] = _settings.NativeLogPath,
                        ["exceptionType"] = exception.GetType().FullName,
                        ["message"] = exception.Message.Length > 240
                            ? exception.Message[..240]
                            : exception.Message
                    });
                }
            }
        }

        var iotcResult = _iotcInitialize2(_settings.TutkInitUdpPort);
        if (iotcResult < 0 && iotcResult != -3)
            throw new InvalidOperationException(
                $"TUTK IOTC_Initialize2 failed with code {iotcResult}. ");

        var avResult = _avInitialize(_settings.TutkAvMaxChannels);
        if (avResult < 0 && avResult != -20031)
            throw new InvalidOperationException(
                $"TUTK avInitialize failed with code {avResult}. ");

        _initialized = true;
        Log("initialize_end", new Dictionary<string, object?>
        {
            ["licenseResult"] = licenseResult,
            ["regionResult"] = regionResult,
            ["nativeLogPathResult"] = nativeLogPathResult,
            ["iotcInitializeResult"] = iotcResult,
            ["avInitializeResult"] = avResult,
            ["regionCode"] = IsRegionDisabled(_settings.TutkRegionCode)
                ? "disabled"
                : _settings.TutkRegionCode,
            ["initUdpPort"] = _settings.TutkInitUdpPort,
            ["avMaxChannels"] = _settings.TutkAvMaxChannels
        });
        LogSdkVersions();
        LogAvBufferExports();
    }

    public string DiagnosticLogPath => _diagnosticLog.Path;

    public int ConnectByUid(
        string uid,
        string region = DefaultCnRegion,
        int timeoutSeconds = 10)
    {
        var authKey = _settings.TutkAuthKey;
        if (authKey.Length != IotcAuthKeyLength || !authKey.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException("iotc_auth_key must contain 8 ASCII letters or digits.");
        var authKeyBytes = Encoding.ASCII.GetBytes(authKey);

        var sessionIdStart = Stopwatch.GetTimestamp();
        var sessionId = _getSessionId();
        Log("iotc_get_session_id", new Dictionary<string, object?>
        {
            ["result"] = sessionId,
            ["durationMs"] = Stopwatch.GetElapsedTime(sessionIdStart).TotalMilliseconds
        });
        if (sessionId < 0)
            return sessionId;

        if (string.IsNullOrEmpty(region))
            region = string.Empty;
        if (Encoding.ASCII.GetByteCount(region) >= IotcDeviceRegionLength)
            throw new InvalidOperationException(
                $"TUTK device_region must be shorter than {IotcDeviceRegionLength} bytes.");

        var deviceRegionBytes = new byte[IotcDeviceRegionLength];
        if (region.Length > 0)
            Encoding.ASCII.GetBytes(region, 0, region.Length, deviceRegionBytes, 0);

        var nativeSize = Marshal.SizeOf<IotcConnectInput>();
        if (nativeSize != IotcConnectInputSize)
            throw new InvalidOperationException(
                $"Unexpected TUTK IOTC input size: {nativeSize}; expected {IotcConnectInputSize}.");

        var input = new IotcConnectInput
        {
            cb = IotcConnectInputSize,
            // AUTHENTICATE_BY_KEY is 0 in the TUTK IOTC ABI. The AV
            // identity/token is intentionally passed later to avClientStartEx.
            authentication_type = 0,
            auth_key = authKeyBytes,
            device_region = deviceRegionBytes,
            timeout = Math.Max(1, timeoutSeconds),
            data_transmit_mode = 0
        };

        var connectStart = Stopwatch.GetTimestamp();
        Log("iotc_connect_begin", new Dictionary<string, object?>
        {
            ["sid"] = sessionId,
            ["uidPresent"] = !string.IsNullOrEmpty(uid),
            ["uidCharLength"] = uid.Length,
            ["regionByteLength"] = Encoding.ASCII.GetByteCount(region),
            ["timeoutSeconds"] = input.timeout,
            ["authenticationType"] = input.authentication_type,
            ["authKeyByteLength"] = input.auth_key.Length,
            ["dataTransmitMode"] = input.data_transmit_mode,
            ["inputSize"] = nativeSize
        });
        var connectedSid = _connectByUidEx(uid, sessionId, ref input);
        Log("iotc_connect_end", new Dictionary<string, object?>
        {
            ["sid"] = sessionId,
            ["result"] = connectedSid,
            ["durationMs"] = Stopwatch.GetElapsedTime(connectStart).TotalMilliseconds
        });
        if (connectedSid < 0)
        {
            try { _sessionClose(sessionId); } catch { }
        }
        return connectedSid;
    }

    public int WaitForSessionReady(
        int sid,
        int timeoutSeconds = 10,
        CancellationToken cancellationToken = default)
    {
        if (sid < 0)
            return sid;

        LastSessionInfo = null;
        var result = -1;
        var attempts = Math.Max(1, timeoutSeconds);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var checkStart = Stopwatch.GetTimestamp();
            result = SessionCheckEx(sid, out var infoBytes);

            var sessionInfo = ReadSessionInfo(infoBytes);
            LastSessionInfo = sessionInfo;
            var fields = sessionInfo.ToDiagnosticFields();
            fields["bufferBytes"] = IotcSessionInfoBufferSize;
            fields["sizeField"] = BinaryPrimitives.ReadUInt32LittleEndian(
                infoBytes.AsSpan(0, 4));
            fields["sid"] = sid;
            fields["attempt"] = attempt + 1;
            fields["maxAttempts"] = attempts;
            fields["result"] = result;
            fields["durationMs"] = Stopwatch.GetElapsedTime(checkStart).TotalMilliseconds;
            fields["periodic"] = false;
            Log("iotc_session_check", fields);

            if (result >= 0)
                return result;

            // Android retries only the transient "not ready" result.
            if (result != -1)
                return result;

            if (attempt + 1 < attempts)
                Thread.Sleep(1000);
        }

        return result;
    }

    public int SessionCheckEx(int sid, out byte[] sessionInfoBytes)
    {
        sessionInfoBytes = new byte[IotcSessionInfoBufferSize];
        var info = Marshal.AllocHGlobal(IotcSessionInfoBufferSize);
        try
        {
            // Allocate and clear a private buffer for every call. This keeps
            // periodic checks independent from all other native callers.
            Marshal.Copy(sessionInfoBytes, 0, info, sessionInfoBytes.Length);
            // The Windows DLL accepts the complete 0xA0 St_SInfoEx version.
            Marshal.WriteInt32(info, IotcSessionInfoExSize);
            var result = _sessionCheckEx(sid, info);
            Marshal.Copy(info, sessionInfoBytes, 0, sessionInfoBytes.Length);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }

    public int ConnectStopBySid(int sid) => _connectStopBySid(sid);
    public void SessionClose(int sid) => _sessionClose(sid);
    public int? SessionChannelOff(int sid, int channel) => _sessionChannelOff?.Invoke(sid, channel);

    private static bool IsRegionDisabled(string? region) =>
        string.IsNullOrWhiteSpace(region) ||
        string.Equals(region.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    private void LogAbiLayouts()
    {
        Log("abi_layout", new Dictionary<string, object?>
        {
            ["iotcConnectInputSize"] = Marshal.SizeOf<IotcConnectInput>(),
            ["iotcConnectInputOffsets"] = GetOffsets<IotcConnectInput>(
                "cb", "authentication_type", "auth_key", "device_region",
                "timeout", "data_transmit_mode"),
            ["sessionInfoBufferSize"] = IotcSessionInfoBufferSize,
            ["sessionInfoRequestedSize"] = IotcSessionInfoExSize,
            ["sessionInfoFieldOffsets"] = new Dictionary<string, int>
            {
                ["size"] = 0,
                ["mode"] = 4,
                ["c_or_d"] = 5,
                ["uid"] = 6,
                ["remote_ip"] = 27,
                ["remote_port"] = 74,
                ["tx_packet_count"] = 76,
                ["rx_packet_count"] = 80,
                ["iotc_version"] = 84,
                ["vendor_id"] = 88,
                ["product_id"] = 90,
                ["group_id"] = 92,
                ["is_secure"] = 94,
                ["local_nat_type"] = 95,
                ["remote_nat_type"] = 96,
                ["relay_type"] = 97,
                ["net_state"] = 100,
                ["remote_wan_ip"] = 104,
                ["remote_wan_port"] = 152
            },
            ["avStartInputSize"] = Marshal.SizeOf<AvClientStartInConfig>(),
            ["avStartInputOffsets"] = GetOffsets<AvClientStartInConfig>(
                "cb", "iotc_session_id", "iotc_channel_id", "timeout_sec",
                "account_or_identity", "password_or_token", "resend",
                "security_mode", "auth_type", "sync_recv_data",
                "dtls_cipher_suites"),
            ["avStartOutputSize"] = Marshal.SizeOf<AvClientStartOutConfig>(),
            ["avStartOutputOffsets"] = GetOffsets<AvClientStartOutConfig>(
                "cb", "server_type", "resend", "two_way_streaming",
                "sync_recv_data", "security_mode")
        });
    }

    private void LogSdkVersions()
    {
        string? iotcVersion = null;
        string? avVersion = null;
        int? avVersionNumber = null;
        try
        {
            if (_iotcGetVersionString is not null)
                iotcVersion = ReadNativeString(_iotcGetVersionString());
        }
        catch (Exception exception)
        {
            iotcVersion = $"error:{exception.GetType().Name}";
        }

        try
        {
            if (_avGetVersionString is not null)
                avVersion = ReadNativeString(_avGetVersionString());
        }
        catch (Exception exception)
        {
            avVersion = $"error:{exception.GetType().Name}";
        }

        try
        {
            if (_avGetVersion is not null)
                avVersionNumber = _avGetVersion();
        }
        catch
        {
            // The string version is the primary diagnostic. Numeric version
            // exports differ between SDK generations, so absence is benign.
        }

        Log("sdk_versions", new Dictionary<string, object?>
        {
            ["iotc"] = iotcVersion ?? "unavailable",
            ["av"] = avVersion ?? "unavailable",
            ["avNumeric"] = avVersionNumber,
            ["rdt"] = _settings.RdtHeartbeatMode == "off"
                ? "disabled" : "lazy-load-on-session-start"
        });
    }

    private void LogAvBufferExports()
    {
        Log("av_buffer_exports", new Dictionary<string, object?>
        {
            ["avClientSetMaxBufSize"] = _avClientSetMaxBufSize is not null,
            ["avClientSetRecvBufMaxSize"] = _avClientSetRecvBufMaxSize is not null,
            ["avClientRecvBufUsageRate"] = _avClientRecvBufUsageRate is not null
        });
    }

    private static TutkSessionInfoSnapshot ReadSessionInfo(ReadOnlySpan<byte> bytes)
    {
        return TutkSessionInfoSnapshot.FromWire(TutkSessionInfoProtocol.Parse(bytes));
    }

    private static Dictionary<string, int> GetOffsets<T>(params string[] fieldNames)
    {
        var offsets = new Dictionary<string, int>(fieldNames.Length);
        foreach (var fieldName in fieldNames)
            offsets[fieldName] = Marshal.OffsetOf<T>(fieldName).ToInt32();
        return offsets;
    }

    private void Log(string eventName, IReadOnlyDictionary<string, object?> fields)
    {
        _diagnosticLog.Write(eventName, fields);
    }

    public int AvClientStartEx(
        int sid, string account, string password, int timeoutSeconds,
        int channel, int resend, int securityMode, int authType,
        TutkTextEncodingMode textEncoding = TutkTextEncodingMode.NativeAnsi,
        string streamName = "video")
    {
        if (account.Contains('\0') || password.Contains('\0'))
            throw new InvalidOperationException(
                "TUTK account/token must not contain NUL characters because C will be truncated. ");

        using var accountText = TutkNativeCString.Create(account, textEncoding);
        using var tokenText = TutkNativeCString.Create(password, textEncoding);
        var callStart = Stopwatch.GetTimestamp();
        var inputSize = Marshal.SizeOf<AvClientStartInConfig>();
        var outputSize = Marshal.SizeOf<AvClientStartOutConfig>();
        Log("av_start_begin", new Dictionary<string, object?>
        {
            ["stream"] = streamName,
            ["sid"] = sid,
            ["channel"] = channel,
            ["timeoutSeconds"] = timeoutSeconds,
            ["resend"] = resend,
            ["securityMode"] = securityMode,
            ["authType"] = authType,
            ["textEncoding"] = textEncoding == TutkTextEncodingMode.NativeAnsi
                ? "native-ANSI"
                : "UTF-8",
            ["account"] = new Dictionary<string, object?>(accountText.ToMetadata())
            {
                ["masked"] = SensitiveDataMasker.MaskAccount(account)
            },
            ["token"] = tokenText.ToMetadata(),
            ["inputSize"] = inputSize,
            ["outputSize"] = outputSize
        });

        try
        {
            var input = new AvClientStartInConfig
            {
                cb = inputSize,
                auth_type = authType,
                iotc_channel_id = channel,
                iotc_session_id = sid,
                resend = resend,
                security_mode = securityMode,
                sync_recv_data = 0,
                timeout_sec = timeoutSeconds,
                account_or_identity = accountText.Pointer,
                password_or_token = tokenText.Pointer,
                dtls_cipher_suites = 0
            };
            var output = new AvClientStartOutConfig
            {
                cb = outputSize
            };
            var result = _avClientStartEx(ref input, ref output);
            Log("av_start_end", new Dictionary<string, object?>
            {
                ["stream"] = streamName,
                ["sid"] = sid,
                ["channel"] = channel,
                ["result"] = result,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds,
                ["serverType"] = output.server_type,
                ["resend"] = output.resend,
                ["twoWayStreaming"] = output.two_way_streaming,
                ["syncRecvData"] = output.sync_recv_data,
                ["securityMode"] = output.security_mode
            });
            return result;
        }
        catch (Exception exception)
        {
            Log("av_start_exception", new Dictionary<string, object?>
            {
                ["stream"] = streamName,
                ["sid"] = sid,
                ["channel"] = channel,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds,
                ["exceptionType"] = exception.GetType().FullName,
                ["message"] = exception.Message
            });
            throw;
        }
    }

    public bool AvClientRecvBufUsageRateAvailable =>
        _avClientRecvBufUsageRate is not null;

    public void ConfigureAvBuffers(
        int sessionGeneration,
        int sid,
        int avIndex,
        int requestedBytes)
    {
        const int MaximumBufferBytes = 64 * 1024 * 1024;
        var effectiveBytes = Math.Clamp(requestedBytes, 0, MaximumBufferBytes);
        var exportsAvailable = new Dictionary<string, bool>
        {
            ["avClientSetMaxBufSize"] = _avClientSetMaxBufSize is not null,
            ["avClientSetRecvBufMaxSize"] = _avClientSetRecvBufMaxSize is not null,
            ["avClientRecvBufUsageRate"] = _avClientRecvBufUsageRate is not null
        };
        object? globalResult = "skipped";
        object? receiveResult = "skipped";
        string? globalException = null;
        string? receiveException = null;
        var callStart = Stopwatch.GetTimestamp();

        if (effectiveBytes > 0)
        {
            if (_avClientSetMaxBufSize is null)
            {
                globalResult = "export-unavailable";
            }
            else
            {
                try
                {
                    _avClientSetMaxBufSize(effectiveBytes);
                    globalResult = "ok";
                }
                catch (Exception exception)
                {
                    globalResult = "exception";
                    globalException = DescribeException(exception);
                }
            }

            if (_avClientSetRecvBufMaxSize is null)
            {
                receiveResult = "export-unavailable";
            }
            else
            {
                try
                {
                    receiveResult = _avClientSetRecvBufMaxSize(avIndex, effectiveBytes);
                }
                catch (Exception exception)
                {
                    receiveResult = "exception";
                    receiveException = DescribeException(exception);
                }
            }
        }

        Log("av_buffer_config", new Dictionary<string, object?>
        {
            ["sessionGeneration"] = sessionGeneration,
            ["sid"] = sid,
            ["avIndex"] = avIndex,
            ["requestedBufferBytes"] = requestedBytes,
            ["globalBufferBytes"] = effectiveBytes,
            ["receiveBufferBytes"] = effectiveBytes,
            ["setGlobalResult"] = globalResult,
            ["setReceiveResult"] = receiveResult,
            ["globalException"] = globalException,
            ["receiveException"] = receiveException,
            ["exportsAvailable"] = exportsAvailable,
            ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds
        });
    }

    public float AvClientRecvBufUsageRate(int avIndex)
    {
        if (_avClientRecvBufUsageRate is null)
            throw new MissingMethodException(
                "AVAPIs.dll does not export avClientRecvBufUsageRate. ");
        return _avClientRecvBufUsageRate(avIndex);
    }

    public int AvSendIoCtrl(int avIndex, int ioCtrlType, byte[]? data)
    {
        nint pointer = 0;
        var size = data?.Length ?? 0;
        var callStart = Stopwatch.GetTimestamp();
        if (size > 0)
        {
            pointer = Marshal.AllocHGlobal(size);
            Marshal.Copy(data!, 0, pointer, size);
        }

        try
        {
            Log("av_send_io_ctrl_begin", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["ioCtrlType"] = ioCtrlType,
                ["dataBytes"] = size
            });
            var result = _avSendIoCtrl(avIndex, ioCtrlType, pointer, size);
            Log("av_send_io_ctrl", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["ioCtrlType"] = ioCtrlType,
                ["dataBytes"] = size,
                ["result"] = result,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds
            });
            return result;
        }
        catch (Exception exception)
        {
            Log("av_send_io_ctrl_error", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["ioCtrlType"] = ioCtrlType,
                ["dataBytes"] = size,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds,
                ["exceptionType"] = exception.GetType().FullName,
                ["message"] = exception.Message.Length > 240
                    ? exception.Message[..240]
                    : exception.Message
            });
            throw;
        }
        finally
        {
            if (pointer != 0) Marshal.FreeHGlobal(pointer);
        }
    }

    public bool AvSendFrameDataAvailable => _avSendFrameData is not null;

    public int AvSendFrameData(
        int avIndex,
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> frameInfo)
    {
        var send = _avSendFrameData
            ?? throw new MissingMethodException("AVAPIs.dll does not export avSendFrameData. ");
        nint dataPointer = 0;
        nint frameInfoPointer = 0;
        try
        {
            if (!data.IsEmpty)
            {
                dataPointer = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data.ToArray(), 0, dataPointer, data.Length);
            }
            if (!frameInfo.IsEmpty)
            {
                frameInfoPointer = Marshal.AllocHGlobal(frameInfo.Length);
                Marshal.Copy(frameInfo.ToArray(), 0, frameInfoPointer, frameInfo.Length);
            }
            var result = send(
                avIndex, dataPointer, data.Length, frameInfoPointer, frameInfo.Length);
            Log("av_send_frame_data", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["dataBytes"] = data.Length,
                ["frameInfoBytes"] = frameInfo.Length,
                ["result"] = result
            });
            return result;
        }
        finally
        {
            if (frameInfoPointer != 0) Marshal.FreeHGlobal(frameInfoPointer);
            if (dataPointer != 0) Marshal.FreeHGlobal(dataPointer);
        }
    }

    public void AvClientStop(int avIndex) => _avClientStop(avIndex);
    public int AvClientCleanBuf(int avIndex) => _avClientCleanBuf(avIndex);

    public bool AvClientExit(int sid, int channel)
    {
        if (_avClientExit is null)
        {
            Log("av_client_exit", new Dictionary<string, object?>
            {
                ["sid"] = sid,
                ["channel"] = channel,
                ["exportsAvailable"] = false
            });
            return false;
        }
        try
        {
            _avClientExit(sid, channel);
            Log("av_client_exit", new Dictionary<string, object?>
            {
                ["sid"] = sid,
                ["channel"] = channel,
                ["exportsAvailable"] = true
            });
            return true;
        }
        catch (Exception exception)
        {
            Log("av_client_exit_error", new Dictionary<string, object?>
            {
                ["sid"] = sid,
                ["channel"] = channel,
                ["exceptionType"] = exception.GetType().FullName,
                ["message"] = exception.Message.Length > 240
                    ? exception.Message[..240]
                    : exception.Message
            });
            return false;
        }
    }

    public bool AvSendIoCtrlExit(int avIndex)
    {
        if (_avSendIoCtrlExit is null)
        {
            Log("av_send_io_ctrl_exit", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["exportsAvailable"] = false,
                ["result"] = null
            });
            return false;
        }

        var callStart = Stopwatch.GetTimestamp();
        try
        {
            _avSendIoCtrlExit(avIndex);
            Log("av_send_io_ctrl_exit", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["exportsAvailable"] = true,
                ["result"] = 0,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds
            });
            return true;
        }
        catch (Exception exception)
        {
            Log("av_send_io_ctrl_exit", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["exportsAvailable"] = true,
                ["result"] = null,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds,
                ["exceptionType"] = exception.GetType().FullName,
                ["message"] = exception.Message.Length > 240
                    ? exception.Message[..240]
                    : exception.Message
            });
            return false;
        }
    }

    public void WriteDiagnostic(
        string eventName,
        IReadOnlyDictionary<string, object?> fields) => Log(eventName, fields);

    public int AvRecvFrameData2(
        int avIndex, byte[] frameData, int frameDataSize, int[] outBufSize,
        int[] outFrameSize, byte[] frameInfo, int frameInfoSizeCapacity,
        int[] outFrameInfoSize, uint[] frameNumber,
        bool suppressTimeoutLog = false)
    {
        var callStart = Stopwatch.GetTimestamp();
        var result = _avRecvFrameData2(
            avIndex, frameData, frameDataSize, outBufSize, outFrameSize,
            frameInfo, frameInfoSizeCapacity, outFrameInfoSize, frameNumber);
        if ((!suppressTimeoutLog && result != -20012) ||
            (suppressTimeoutLog && result is not -20011 and not -20012))
        {
            Log("av_recv_frame_data2", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["result"] = result,
                ["outBufSize"] = outBufSize.Length > 0 ? outBufSize[0] : null,
                ["outFrameSize"] = outFrameSize.Length > 0 ? outFrameSize[0] : null,
                ["outFrameInfoSize"] = outFrameInfoSize.Length > 0 ? outFrameInfoSize[0] : null,
                ["frameNumber"] = frameNumber.Length > 0 ? frameNumber[0] : null,
                ["frameDataCapacity"] = frameDataSize,
                ["frameInfoCapacity"] = frameInfoSizeCapacity,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds
            });
        }
        return result;
    }

    public int AvRecvIoCtrl(
        int avIndex, int[] ioCtrlType, byte[] data, uint timeoutSeconds)
    {
        var callStart = Stopwatch.GetTimestamp();
        var result = _avRecvIoCtrl(
            avIndex, ioCtrlType, data, data.Length, timeoutSeconds);
        if (result >= 0 || result is not -20011 and not -20012)
        {
            // Only capture the short audio-start response.
            var responseHex = ioCtrlType.Length > 0 && ioCtrlType[0] == 39221
                && result is > 0 and <= 16
                && result <= data.Length
                ? Convert.ToHexString(data.AsSpan(0, result))
                : null;
            Log("av_recv_io_ctrl", new Dictionary<string, object?>
            {
                ["avIndex"] = avIndex,
                ["result"] = result,
                ["ioCtrlType"] = ioCtrlType.Length > 0 ? ioCtrlType[0] : null,
                ["responseHex"] = responseHex,
                ["dataCapacity"] = data.Length,
                ["timeoutSeconds"] = timeoutSeconds,
                ["durationMs"] = Stopwatch.GetElapsedTime(callStart).TotalMilliseconds
            });
        }
        return result;
    }



    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_initialized)
        {
            _rdtApi?.Dispose();
            try { _avDeInitialize(); } catch { }
            try { _iotcDeInitialize(); } catch { }
        }

        _diagnosticLog.Dispose();

        NativeLibrary.Free(_avHandle);
        NativeLibrary.Free(_iotcHandle);
    }

    private static T Resolve<T>(nint handle, string name) where T : Delegate
    {
        var address = NativeLibrary.GetExport(handle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static T? ResolveOptional<T>(nint handle, string name) where T : Delegate
    {
        try
        {
            var address = NativeLibrary.GetExport(handle, name);
            return Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string DescribeException(Exception exception)
    {
        var message = exception.Message ?? string.Empty;
        return message.Length > 240
            ? $"{exception.GetType().Name}:{message[..240]}"
            : $"{exception.GetType().Name}:{message}";
    }

    private static string? ReadNativeString(nint pointer)
    {
        return pointer == 0 ? null : Marshal.PtrToStringAnsi(pointer);
    }

    private static string ResolveLibraryPath(string? directory, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(directory))
            return Path.GetFullPath(Path.Combine(directory, fileName));

        return Path.Combine(NativeDependencies.DirectoryPath, fileName);
    }
}






