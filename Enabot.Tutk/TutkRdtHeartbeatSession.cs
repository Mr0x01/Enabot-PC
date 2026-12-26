using System.Diagnostics;
using System.Collections.Concurrent;

namespace Enabot.Tutk;

internal interface ITutkRdtTransport
{
    int Create(int sid, uint timeoutMs, byte channel);
    int Read(int index, byte[] buffer, int size, uint timeoutMs);
    int Write(int index, byte[] buffer, int size);
    int Flush(int index);
    int Abort(int index);
    int Destroy(int index);
}

internal static class TutkRdtHeartbeatProtocol
{
    // Android 2.2.0 capture: MAVLink v1, msg 222, extra_value=0,
    // seq/sysid/compid=0. CRC_EXTRA=182; CRC wire order is 64 F1.
    public static byte[] CreateFrame() =>
        new byte[] { 0xFE, 2, 0, 0, 0, 222, 0, 0, 0x64, 0xF1 };
}

internal sealed class TutkRdtHeartbeatSession : IDisposable
{
    private sealed record PendingMotionFrame(
        byte[] Bytes,
        long InputVersion,
        int SessionGeneration,
        bool IsNeutral,
        long PublishedTimestamp,
        TaskCompletionSource<bool>? Completion);
    private sealed record PendingActionFrame(
        byte[] Bytes,
        int SessionGeneration,
        long ExpectedNeutralInputVersion,
        TaskCompletionSource<bool>? Completion);

    private readonly ITutkRdtTransport _api;
    private readonly int _index;
    private readonly int _sid;
    private readonly int _generation;
    private readonly Action<string, Dictionary<string, object?>> _log;
    private readonly Action<Exception> _failed;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private readonly Task _writer;
    private readonly Task _outboundWriter;
    private int _disposed;
    private int _failure;
    private readonly object _releaseGate = new();
    private bool _released;
    private int _abortResult;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _outboundSignal = new(0, 1);
    private readonly ConcurrentQueue<PendingActionFrame> _actionFrames = new();
    private readonly object _motionStateGate = new();
    private PendingMotionFrame? _latestMotionFrame;
    private long _lastPublishedMotionVersion = -1;
    private long _lastCompletedNeutralVersion = -1;
    private int _queuedActionFrames;
    private long _motionWindowStart = Stopwatch.GetTimestamp();
    private long _lastMotionWriteTimestamp;
    private int _motionWindowFrames;
    private double _motionWindowMinIntervalMs = double.PositiveInfinity;
    private double _motionWindowMaxIntervalMs;
    private long _lastLoggedMotionVersion = -1;

    public TutkRdtHeartbeatSession(ITutkRdtTransport api, int sid, int generation,
        bool heartbeat, Action<string, Dictionary<string, object?>> log,
        Action<Exception> failed)
    {
        _api = api;
        _sid = sid;
        _generation = generation;
        _log = log;
        _failed = failed;
        var start = Stopwatch.GetTimestamp();
        _index = api.Create(sid, 5000, 1);
        Log("rdt_create", new()
        {
            ["timeoutMs"] = 5000, ["result"] = _index,
            ["mode"] = heartbeat ? "heartbeat" : "read",
            ["durationMs"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds
        });
        if (_index < 0)
        {
            _stop.Dispose();
            throw new InvalidOperationException($"RDT_Create(SID={sid},5000,1) failed: {_index}.Set FAKEROLA_TUTK_RDT_MODE=off to disable heartbeat.");
        }
        _reader = Task.Run(ReadLoop);
        _writer = heartbeat ? Task.Run(HeartbeatLoop) : Task.CompletedTask;
        _outboundWriter = Task.Run(OutboundLoop);
    }

    private async Task HeartbeatLoop()
    {
        long sequence = 0;
        var frame = TutkRdtHeartbeatProtocol.CreateFrame();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var (written, flushed, durationMs) = SendSerializedFrame(frame);
                Log("rdt_heartbeat_send", new()
                {
                    ["sequence"] = ++sequence, ["payloadHex"] = Convert.ToHexString(frame),
                    ["writeResult"] = written, ["flushResult"] = flushed,
                    ["durationMs"] = durationMs
                });
                if (_stop.IsCancellationRequested) break;
                if (written != frame.Length || flushed is null or < 0)
                    throw new InvalidOperationException($"RDT heartbeat failed: write={written}, flush={flushed}.");
                await Task.Delay(2000, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex); }
        finally { Log("rdt_heartbeat_end", new() { ["sent"] = sequence }); }
    }

    public bool QueueMotionFrame(byte[] frame, long inputVersion, int sessionGeneration, bool isNeutral) =>
        QueueMotionFrameCore(frame, inputVersion, sessionGeneration, isNeutral, completion: null);

    public Task<bool> QueueMotionFrameAsync(
        byte[] frame, long inputVersion, int sessionGeneration, bool isNeutral)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return QueueMotionFrameCore(frame, inputVersion, sessionGeneration, isNeutral, completion)
            ? completion.Task
            : Task.FromResult(false);
    }

    private bool QueueMotionFrameCore(
        byte[] frame,
        long inputVersion,
        int sessionGeneration,
        bool isNeutral,
        TaskCompletionSource<bool>? completion)
    {
        if (frame is null || frame.Length == 0 || _stop.IsCancellationRequested ||
            Volatile.Read(ref _disposed) != 0 || sessionGeneration != _generation)
            return false;

        var pending = new PendingMotionFrame(
            frame.ToArray(), inputVersion, sessionGeneration, isNeutral,
            Stopwatch.GetTimestamp(), completion);
        PendingMotionFrame? replaced;
        lock (_motionStateGate)
        {
            if (inputVersion <= _lastPublishedMotionVersion)
                return false;
            _lastPublishedMotionVersion = inputVersion;
            replaced = _latestMotionFrame;
            Volatile.Write(ref _latestMotionFrame, pending);
        }
        replaced?.Completion?.TrySetResult(false);
        Log("rdt_motion_publish", new()
        {
            ["inputVersion"] = inputVersion,
            ["isNeutral"] = isNeutral,
            ["payloadHex"] = Convert.ToHexString(pending.Bytes)
        });
        SignalOutbound();
        return true;
    }

    public bool QueueActionFrame(byte[] frame, int sessionGeneration, long expectedNeutralInputVersion) =>
        QueueActionFrameCore(frame, sessionGeneration, expectedNeutralInputVersion, completion: null);

    public Task<bool> QueueActionFrameAsync(byte[] frame, int sessionGeneration, long expectedNeutralInputVersion)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return QueueActionFrameCore(frame, sessionGeneration, expectedNeutralInputVersion, completion)
            ? completion.Task
            : Task.FromResult(false);
    }

    private bool QueueActionFrameCore(
        byte[] frame, int sessionGeneration, long expectedNeutralInputVersion,
        TaskCompletionSource<bool>? completion)
    {
        if (frame is null || frame.Length == 0 || _stop.IsCancellationRequested ||
            Volatile.Read(ref _disposed) != 0 || sessionGeneration != _generation)
            return false;

        if (!HasCompletedNeutralState(expectedNeutralInputVersion)) return false;

        if (Interlocked.Increment(ref _queuedActionFrames) > 16)
        {
            Interlocked.Decrement(ref _queuedActionFrames);
            return false;
        }

        _actionFrames.Enqueue(new PendingActionFrame(
            frame.ToArray(), sessionGeneration, expectedNeutralInputVersion, completion));
        SignalOutbound();
        return true;
    }

    private async Task OutboundLoop()
    {
        var lastObservedMotionVersion = -1L;
        Task signalWait = _outboundSignal.WaitAsync(_stop.Token);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var latest = Volatile.Read(ref _latestMotionFrame);
                if (latest is not null && latest.InputVersion != lastObservedMotionVersion)
                {
                    lastObservedMotionVersion = latest.InputVersion;
                    var requiredFrames = latest.IsNeutral ? 3 : 1;
                    var sentFrames = 0;
                    for (var index = 0; index < requiredFrames; index++)
                    {
                        if (!IsCurrentMotion(latest)) break;
                        if (!await SendMotionFrameAsync(latest).ConfigureAwait(false)) break;
                        sentFrames++;
                        if (index + 1 < requiredFrames)
                        {
                            var wait = await WaitForNextMotionIntervalAsync(latest, signalWait).ConfigureAwait(false);
                            signalWait = wait.SignalWait;
                            if (!wait.Continue)
                            {
                                sentFrames = 0;
                                break;
                            }
                        }
                    }

                    if (IsCurrentMotion(latest) && sentFrames == requiredFrames)
                    {
                        if (latest.IsNeutral)
                        {
                            lock (_motionStateGate)
                                if (_latestMotionFrame?.InputVersion == latest.InputVersion)
                                    _lastCompletedNeutralVersion = latest.InputVersion;
                        }
                        latest.Completion?.TrySetResult(true);
                    }
                    else latest.Completion?.TrySetResult(false);
                    continue;
                }

                if (_actionFrames.TryDequeue(out var action))
                {
                    Interlocked.Decrement(ref _queuedActionFrames);
                    try
                    {
                        if (action.SessionGeneration != _generation ||
                            !HasCompletedNeutralState(action.ExpectedNeutralInputVersion))
                        {
                            action.Completion?.TrySetResult(false);
                            Log("rdt_action_rejected", new()
                            {
                                ["reason"] = action.SessionGeneration != _generation
                                    ? "stale_session_generation"
                                    : "neutral_state_superseded",
                                ["sessionGeneration"] = action.SessionGeneration,
                                ["expectedNeutralInputVersion"] = action.ExpectedNeutralInputVersion
                            });
                            continue;
                        }

                        var result = SendSerializedFrame(action.Bytes);
                        EnsureWriteSucceeded(result.Written, result.Flushed, action.Bytes.Length, "Action");
                        action.Completion?.TrySetResult(true);
                        Log("rdt_action_send", new()
                        {
                            ["payloadHex"] = Convert.ToHexString(action.Bytes),
                            ["writeResult"] = result.Written,
                            ["flushResult"] = result.Flushed,
                            ["durationMs"] = result.DurationMs,
                            ["sessionGeneration"] = action.SessionGeneration
                        });
                    }
                    catch
                    {
                        action.Completion?.TrySetResult(false);
                        throw;
                    }
                    continue;
                }

                if (latest is not null && !latest.IsNeutral &&
                    latest.InputVersion == lastObservedMotionVersion)
                {
                    if (await WaitForSignalOrTimeoutAsync(signalWait, 50).ConfigureAwait(false))
                    {
                        await signalWait.ConfigureAwait(false);
                        signalWait = _outboundSignal.WaitAsync(_stop.Token);
                        continue;
                    }
                    if (IsCurrentMotion(latest))
                        await SendMotionFrameAsync(latest).ConfigureAwait(false);
                    continue;
                }

                await signalWait.ConfigureAwait(false);
                signalWait = _outboundSignal.WaitAsync(_stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex); }
        finally
        {
            Volatile.Read(ref _latestMotionFrame)?.Completion?.TrySetResult(false);
            while (_actionFrames.TryDequeue(out var action))
            {
                Interlocked.Decrement(ref _queuedActionFrames);
                action.Completion?.TrySetResult(false);
            }
            Log("rdt_control_writer_end", new());
        }
    }

    private async Task<bool> SendMotionFrameAsync(PendingMotionFrame motion)
    {
        var lockWaitStart = Stopwatch.GetTimestamp();
        await _sendGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        var lockWaitMs = Stopwatch.GetElapsedTime(lockWaitStart).TotalMilliseconds;
        try
        {
            if (!IsCurrentMotion(motion)) return false;
            var writeStart = Stopwatch.GetTimestamp();
            var written = _api.Write(_index, motion.Bytes, motion.Bytes.Length);
            var flushed = written == motion.Bytes.Length && !_stop.IsCancellationRequested
                ? _api.Flush(_index)
                : (int?)null;
            var writeMs = Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds;
            EnsureWriteSucceeded(written, flushed, motion.Bytes.Length, "Motion");
            RecordMotionWrite(motion, written, flushed, lockWaitMs, writeMs);
            return true;
        }
        finally { _sendGate.Release(); }
    }

    private async Task<(bool Continue, Task SignalWait)> WaitForNextMotionIntervalAsync(
        PendingMotionFrame motion, Task signalWait)
    {
        var remainingMs = 50d;
        while (remainingMs > 0 && !_stop.IsCancellationRequested)
        {
            if (!IsCurrentMotion(motion)) return (false, signalWait);
            var started = Stopwatch.GetTimestamp();
            if (await WaitForSignalOrTimeoutAsync(signalWait, remainingMs).ConfigureAwait(false))
            {
                await signalWait.ConfigureAwait(false);
                signalWait = _outboundSignal.WaitAsync(_stop.Token);
                // A newly published state takes priority over completing this burst.
                if (!IsCurrentMotion(motion)) return (false, signalWait);
            }
            else return (IsCurrentMotion(motion), signalWait);
            remainingMs -= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        return (IsCurrentMotion(motion), signalWait);
    }

    private async Task<bool> WaitForSignalOrTimeoutAsync(Task signalWait, double milliseconds)
    {
        var delay = Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, milliseconds)), _stop.Token);
        var completed = await Task.WhenAny(signalWait, delay).ConfigureAwait(false);
        if (completed == signalWait) return true;
        await delay.ConfigureAwait(false);
        return false;
    }

    private bool IsCurrentMotion(PendingMotionFrame motion)
    {
        lock (_motionStateGate)
            return motion.SessionGeneration == _generation &&
                   _latestMotionFrame?.InputVersion == motion.InputVersion;
    }

    // -1 denotes a fresh session with no manual input. A pending stop is not idle.
    internal long? IdleInputVersion
    {
        get
        {
            lock (_motionStateGate)
            {
                if (_latestMotionFrame is null) return -1;
                return _latestMotionFrame.IsNeutral &&
                       _latestMotionFrame.InputVersion == _lastCompletedNeutralVersion
                    ? _lastCompletedNeutralVersion : null;
            }
        }
    }

    // Check both at enqueue and before writing: a newer Stop invalidates a queued Dock.
    private bool HasCompletedNeutralState(long expectedInputVersion) =>
        IdleInputVersion == expectedInputVersion;

    private void RecordMotionWrite(
        PendingMotionFrame motion, int written, int? flushed, double lockWaitMs, double writeMs)
    {
        var now = Stopwatch.GetTimestamp();
        var intervalMs = _lastMotionWriteTimestamp == 0
            ? (double?)null
            : Stopwatch.GetElapsedTime(_lastMotionWriteTimestamp, now).TotalMilliseconds;
        _lastMotionWriteTimestamp = now;
        _motionWindowFrames++;
        if (intervalMs is { } interval)
        {
            _motionWindowMinIntervalMs = Math.Min(_motionWindowMinIntervalMs, interval);
            _motionWindowMaxIntervalMs = Math.Max(_motionWindowMaxIntervalMs, interval);
        }

        if (_lastLoggedMotionVersion != motion.InputVersion)
        {
            _lastLoggedMotionVersion = motion.InputVersion;
            Log("rdt_motion_send", new()
            {
                ["inputVersion"] = motion.InputVersion,
                ["sessionGeneration"] = motion.SessionGeneration,
                ["payloadHex"] = Convert.ToHexString(motion.Bytes),
                ["writeResult"] = written,
                ["flushResult"] = flushed,
                ["lockWaitMs"] = lockWaitMs,
                ["writeMs"] = writeMs,
                ["publishToWriteMs"] = Stopwatch.GetElapsedTime(motion.PublishedTimestamp, now).TotalMilliseconds
            });
        }

        if (Stopwatch.GetElapsedTime(_motionWindowStart, now).TotalSeconds >= 1)
        {
            Log("rdt_motion_send_stats", new()
            {
                ["inputVersion"] = motion.InputVersion,
                ["sessionGeneration"] = motion.SessionGeneration,
                ["frames"] = _motionWindowFrames,
                ["windowMs"] = Stopwatch.GetElapsedTime(_motionWindowStart, now).TotalMilliseconds,
                ["intervalMinMs"] = double.IsPositiveInfinity(_motionWindowMinIntervalMs) ? null : _motionWindowMinIntervalMs,
                ["intervalMaxMs"] = _motionWindowMaxIntervalMs,
                ["lastIntervalMs"] = intervalMs,
                ["lastWriteMs"] = writeMs,
                ["lastLockWaitMs"] = lockWaitMs
            });
            _motionWindowFrames = 0;
            _motionWindowMinIntervalMs = double.PositiveInfinity;
            _motionWindowMaxIntervalMs = 0;
            _motionWindowStart = now;
        }
    }

    private (int Written, int? Flushed, double DurationMs) SendSerializedFrame(byte[] frame)
    {
        _sendGate.Wait(_stop.Token);
        try
        {
            var start = Stopwatch.GetTimestamp();
            var written = _api.Write(_index, frame, frame.Length);
            var flushed = written == frame.Length && !_stop.IsCancellationRequested
                ? _api.Flush(_index) : (int?)null;
            return (written, flushed, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        finally { _sendGate.Release(); }
    }

    private static void EnsureWriteSucceeded(int written, int? flushed, int expected, string operation)
    {
        if (written != expected || flushed is null or < 0)
            throw new InvalidOperationException(
                $"RDT {operation}send failed: write={written}, flush={flushed}, expected={expected}.");
    }

    private void SignalOutbound()
    {
        try { _outboundSignal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ReadLoop()
    {
        var buffer = new byte[64 * 1024];
        long bytes = 0, reads = 0;
        var lastLog = Stopwatch.GetTimestamp();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var result = _api.Read(_index, buffer, buffer.Length, 500);
                if (_stop.IsCancellationRequested) break;
                if (result < 0 && result != -10007) // RDT_ER_TIMEOUT
                    throw new InvalidOperationException($"RDT_Read failed: {result}.");
                if (result > 0) { bytes += result; reads++; }
                if (Stopwatch.GetElapsedTime(lastLog).TotalSeconds >= 5)
                {
                    Log("rdt_receive_stats", new() { ["receivedBytes"] = bytes, ["reads"] = reads });
                    lastLog = Stopwatch.GetTimestamp();
                }
                if (result == 0) await Task.Delay(10, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex); }
        finally { Log("rdt_receive_end", new() { ["receivedBytes"] = bytes, ["reads"] = reads }); }
    }

    private void Fail(Exception exception)
    {
        if (_stop.IsCancellationRequested || Interlocked.Exchange(ref _failure, 1) != 0) return;
        Log("rdt_error", new() { ["error"] = exception.Message });
        _stop.Cancel();
        AbortChannelOnce();
        // Avoid synchronously disposing/joining the worker that reported failure.
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) == 0) _failed(exception);
        });
    }

    private void Log(string name, Dictionary<string, object?> fields)
    {
        fields["sid"] = _sid;
        fields["rdtIndex"] = _index;
        fields["channel"] = 1;
        fields["sessionGeneration"] = _generation;
        _log(name, fields);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        AbortChannelOnce();
        try { Task.WhenAll(_reader, _writer, _outboundWriter).GetAwaiter().GetResult(); }
        finally
        {
            Log("rdt_close", new() { ["abortResult"] = _abortResult, ["releaseMethod"] = "RDT_Abort" });
            _sendGate.Dispose();
            _outboundSignal.Dispose();
            _stop.Dispose();
        }
    }

    private void AbortChannelOnce()
    {
        lock (_releaseGate)
        {
            if (_released) return;
            _released = true;
            // In this SDK Abort is a terminal release: it stops the native
            // workers, closes the IOTC channel and frees the RDT slot. Calling
            // Destroy (or Abort again) afterwards risks touching a reused ID.
            _abortResult = _api.Abort(_index);
        }
    }
}
