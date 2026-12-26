namespace Enabot.Tutk;

internal enum VideoPlaybackState
{
    Stopped,
    Starting,
    Running,
    Underflow,
    Backlog,
    Resyncing
}

internal readonly record struct VideoPlaybackQueueRange(
    int Depth,
    long OldestPts100ns,
    long NewestPts100ns)
{
    public double SpanMs => Depth <= 1
        ? 0
        : Math.Max(0, (NewestPts100ns - OldestPts100ns) / 10_000d);
}

internal sealed record VideoPlaybackDecision(
    VideoPlaybackState State,
    bool HasTarget,
    long TargetPts100ns,
    double PhaseErrorMs,
    bool Reanchored,
    string? RecoveryReason,
    double RecoveryMagnitudeMs);

internal sealed record VideoPlaybackClockSnapshot(
    VideoPlaybackState State,
    long TargetPts100ns,
    long OldestPts100ns,
    long NewestPts100ns,
    double PhaseErrorMs,
    double BufferSpanMs,
    double MsSinceHandoff,
    string? LastRecoveryReason,
    double LastRecoveryMagnitudeMs);

/// <summary>
/// Maps the synthetic TUTK-session media timeline to a monotonic local clock.
/// It deliberately never uses packet arrival time as capture time.
/// </summary>
internal sealed class VideoPlaybackScheduler
{
    private const long TicksPerMillisecond = 10_000;
    private const double StartupTimeoutMs = 350;
    private const double NoDueRecoveryMs = 180;
    private const double UnderflowRecoveryMs = 250;
    private const double LateInputRecoveryMs = 300;
    private const double OverflowRecoveryMs = 250;
    private const double ReanchorCooldownMs = 750;
    private const double QueueRangeToleranceMs = 40;
    private const double ClockAheadToleranceMs = 150;
    private const double PhaseEmaAlpha = 0.05;
    private const double PhaseCorrectionIntervalMs = 250;
    private const double MaxPhaseCorrectionMs = 1;

    private readonly object _gate = new();
    private long _targetBufferMs;
    private long _firstQueuedTimestamp;
    private long _clockOriginTimestamp;
    private long _clockOriginPts100ns;
    private long _underflowStartedTimestamp;
    private long _noDueStartedTimestamp;
    private long _lateInputStartedTimestamp;
    private long _overflowStartedTimestamp;
    private long _lastOverflowTimestamp;
    private long _lastCorrectionTimestamp;
    private long _lastRecoveryTimestamp;
    private long _lastHandoffTimestamp;
    private long _lastPresentedPts100ns;
    private long _lastOverflowCount;
    private long _lastDecodedCount;
    private long _lastPresentedCount;
    private long _noHandoffStartedTimestamp;
    private long _lastQueueOldestPts100ns;
    private long _lastQueueNewestPts100ns;
    private double _lastQueueSpanMs;
    private double _phaseErrorEmaMs;
    private string? _lastRecoveryReason;
    private double _lastRecoveryMagnitudeMs;
    private VideoPlaybackState _state = VideoPlaybackState.Stopped;
    private VideoPlaybackClockSnapshot _snapshot = new(
        VideoPlaybackState.Stopped, 0, 0, 0, 0, 0, 0, null, 0);

    public VideoPlaybackScheduler(int targetBufferMs)
    {
        SetTargetBufferMs(targetBufferMs);
    }

    public void SetTargetBufferMs(int value)
    {
        if (value is < 100 or > 150)
            throw new ArgumentOutOfRangeException(nameof(value), "Video buffer must be 100–150 ms inclusive.");
        lock (_gate) _targetBufferMs = value;
    }

    public void Start(long nowTimestamp)
    {
        lock (_gate)
        {
            ResetLocked();
            _state = VideoPlaybackState.Starting;
            PublishSnapshotLocked(0, 0, 0, 0, 0, nowTimestamp);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            ResetLocked();
            _state = VideoPlaybackState.Stopped;
            _snapshot = new VideoPlaybackClockSnapshot(
                VideoPlaybackState.Stopped, 0, 0, 0, 0, 0, 0, null, 0);
        }
    }

    public VideoPlaybackDecision Tick(
        long nowTimestamp,
        long stopwatchFrequency,
        VideoPlaybackQueueRange queue,
        int queueCapacity,
        long overflowCount,
        long decodedCount,
        long presentedCount)
    {
        if (stopwatchFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));
        lock (_gate)
        {
            if (_state == VideoPlaybackState.Stopped)
                return new VideoPlaybackDecision(_state, false, 0, 0, false, null, 0);

            if (queue.Depth <= 0)
            {
                var emptyTargetPts = GetTargetPtsLocked(nowTimestamp, stopwatchFrequency);
                if (_clockOriginTimestamp == 0)
                    _state = VideoPlaybackState.Starting;
                else
                {
                    if (_underflowStartedTimestamp == 0)
                        _underflowStartedTimestamp = nowTimestamp;
                    _state = VideoPlaybackState.Underflow;
                }
                ObserveProgressLocked(nowTimestamp, decodedCount, presentedCount);
                PublishSnapshotLocked(emptyTargetPts, _lastQueueOldestPts100ns,
                    _lastQueueNewestPts100ns, 0, _lastQueueSpanMs,
                    nowTimestamp, stopwatchFrequency);
                return new VideoPlaybackDecision(
                    _state, false, emptyTargetPts, 0, false, null, 0);
            }

            _lastQueueOldestPts100ns = queue.OldestPts100ns;
            _lastQueueNewestPts100ns = queue.NewestPts100ns;
            _lastQueueSpanMs = queue.SpanMs;

            if (_firstQueuedTimestamp == 0)
                _firstQueuedTimestamp = nowTimestamp;

            var targetBufferPts = _targetBufferMs * TicksPerMillisecond;
            if (_clockOriginTimestamp == 0)
            {
                var startupAgeMs = TimestampDeltaMilliseconds(
                    nowTimestamp, _firstQueuedTimestamp, stopwatchFrequency);
                var enoughBuffered = queue.Depth >= 3 &&
                                     queue.SpanMs >= _targetBufferMs * 0.65;
                if (!enoughBuffered && startupAgeMs < StartupTimeoutMs)
                {
                    _state = VideoPlaybackState.Starting;
                    ObserveProgressLocked(nowTimestamp, decodedCount, presentedCount);
                    PublishSnapshotLocked(0, queue.OldestPts100ns, queue.NewestPts100ns,
                        0, queue.SpanMs, nowTimestamp, stopwatchFrequency);
                    return new VideoPlaybackDecision(_state, false, 0, 0, false, null, 0);
                }

                var startupAnchor = Math.Max(
                    queue.OldestPts100ns,
                    queue.NewestPts100ns - targetBufferPts);
                _clockOriginPts100ns = startupAnchor;
                _clockOriginTimestamp = nowTimestamp;
                _lastCorrectionTimestamp = nowTimestamp;
                _state = VideoPlaybackState.Running;
                ObserveProgressLocked(nowTimestamp, decodedCount, presentedCount);
                PublishSnapshotLocked(startupAnchor, queue.OldestPts100ns,
                    queue.NewestPts100ns, 0, queue.SpanMs, nowTimestamp, stopwatchFrequency);
                return new VideoPlaybackDecision(_state, true, startupAnchor, 0, false, null, 0);
            }

            var currentTarget = GetTargetPtsLocked(nowTimestamp, stopwatchFrequency);
            var phaseTarget = Math.Max(
                queue.OldestPts100ns, queue.NewestPts100ns - targetBufferPts);
            var phaseErrorMs = (phaseTarget - currentTarget) / 10_000d;

            if (overflowCount > _lastOverflowCount)
            {
                _lastOverflowTimestamp = nowTimestamp;
                if (_overflowStartedTimestamp == 0)
                    _overflowStartedTimestamp = nowTimestamp;
            }
            else if (_overflowStartedTimestamp != 0 &&
                     TimestampDeltaMilliseconds(nowTimestamp, _lastOverflowTimestamp,
                         stopwatchFrequency) > OverflowRecoveryMs)
            {
                _overflowStartedTimestamp = 0;
            }
            _lastOverflowCount = overflowCount;

            ObserveProgressLocked(nowTimestamp, decodedCount, presentedCount);
            var hasDecodedWithoutHandoff = _noHandoffStartedTimestamp != 0 &&
                TimestampDeltaMilliseconds(nowTimestamp, _noHandoffStartedTimestamp,
                    stopwatchFrequency) >= NoDueRecoveryMs;
            var targetBehindQueue = currentTarget + QueueRangeToleranceMs * TicksPerMillisecond <
                                    queue.OldestPts100ns;
            var clockAheadOfInput = currentTarget - queue.NewestPts100ns >
                                    ClockAheadToleranceMs * TicksPerMillisecond;

            if (targetBehindQueue)
            {
                if (_noDueStartedTimestamp == 0) _noDueStartedTimestamp = nowTimestamp;
            }
            else _noDueStartedTimestamp = 0;

            if (clockAheadOfInput)
            {
                if (_lateInputStartedTimestamp == 0) _lateInputStartedTimestamp = nowTimestamp;
            }
            else _lateInputStartedTimestamp = 0;

            string? recoveryReason = null;
            if (IsCooldownComplete(nowTimestamp, stopwatchFrequency))
            {
                if (_underflowStartedTimestamp != 0 &&
                    TimestampDeltaMilliseconds(nowTimestamp, _underflowStartedTimestamp,
                        stopwatchFrequency) >= UnderflowRecoveryMs)
                    recoveryReason = "underflow_resume";
                else if (_noDueStartedTimestamp != 0 && hasDecodedWithoutHandoff &&
                         TimestampDeltaMilliseconds(nowTimestamp, _noDueStartedTimestamp,
                             stopwatchFrequency) >= NoDueRecoveryMs)
                    recoveryReason = _overflowStartedTimestamp != 0 ? "clock_behind_queue_after_overflow" :
                        "clock_behind_queue_without_handoff";
                else if (_lateInputStartedTimestamp != 0 &&
                         TimestampDeltaMilliseconds(nowTimestamp, _lateInputStartedTimestamp,
                             stopwatchFrequency) >= LateInputRecoveryMs)
                    recoveryReason = "clock_ahead_of_late_input";
                else if (_overflowStartedTimestamp != 0 && queue.Depth >= queueCapacity &&
                         hasDecodedWithoutHandoff &&
                         TimestampDeltaMilliseconds(nowTimestamp, _overflowStartedTimestamp,
                             stopwatchFrequency) >= OverflowRecoveryMs)
                    recoveryReason = "sustained_queue_overflow";
            }

            var reanchored = false;
            var recoveryMagnitudeMs = 0d;
            if (recoveryReason is not null)
            {
                var anchor = Math.Max(
                    _lastPresentedPts100ns,
                    Math.Max(queue.OldestPts100ns,
                        queue.NewestPts100ns - targetBufferPts));
                recoveryMagnitudeMs = (anchor - currentTarget) / 10_000d;
                _clockOriginPts100ns = anchor;
                _clockOriginTimestamp = nowTimestamp;
                _lastRecoveryTimestamp = nowTimestamp;
                _lastRecoveryReason = recoveryReason;
                _lastRecoveryMagnitudeMs = recoveryMagnitudeMs;
                _lastCorrectionTimestamp = nowTimestamp;
                _phaseErrorEmaMs = 0;
                _underflowStartedTimestamp = 0;
                _noDueStartedTimestamp = 0;
                _lateInputStartedTimestamp = 0;
                _overflowStartedTimestamp = 0;
                currentTarget = anchor;
                phaseErrorMs = 0;
                reanchored = true;
                _state = VideoPlaybackState.Resyncing;
            }
            else
            {
                _state = queue.Depth >= queueCapacity
                    ? VideoPlaybackState.Backlog
                    : VideoPlaybackState.Running;
                ApplyBoundedPhaseCorrectionLocked(
                    nowTimestamp, stopwatchFrequency, phaseErrorMs);
                currentTarget = Math.Max(
                    _lastPresentedPts100ns,
                    GetTargetPtsLocked(nowTimestamp, stopwatchFrequency));
            }

            if (_underflowStartedTimestamp != 0 &&
                TimestampDeltaMilliseconds(nowTimestamp, _underflowStartedTimestamp,
                    stopwatchFrequency) < UnderflowRecoveryMs)
                _underflowStartedTimestamp = 0;
            PublishSnapshotLocked(currentTarget, queue.OldestPts100ns,
                queue.NewestPts100ns, phaseErrorMs, queue.SpanMs,
                nowTimestamp, stopwatchFrequency, recoveryReason, recoveryMagnitudeMs);
            return new VideoPlaybackDecision(
                _state, true, currentTarget, phaseErrorMs, reanchored,
                recoveryReason, recoveryMagnitudeMs);
        }
    }

    public void MarkFrameHandedOff(long pts100ns, long nowTimestamp, bool transferred)
    {
        lock (_gate)
        {
            if (transferred)
            {
                _lastPresentedPts100ns = Math.Max(_lastPresentedPts100ns, pts100ns);
                _lastHandoffTimestamp = nowTimestamp;
                _noHandoffStartedTimestamp = 0;
                _underflowStartedTimestamp = 0;
            }
        }
    }

    public VideoPlaybackClockSnapshot GetSnapshot()
    {
        lock (_gate) return _snapshot;
    }

    private void ApplyBoundedPhaseCorrectionLocked(
        long nowTimestamp, long stopwatchFrequency, double phaseErrorMs)
    {
        _phaseErrorEmaMs = _phaseErrorEmaMs == 0
            ? phaseErrorMs
            : _phaseErrorEmaMs * (1 - PhaseEmaAlpha) + phaseErrorMs * PhaseEmaAlpha;
        if (_lastCorrectionTimestamp == 0 ||
            TimestampDeltaMilliseconds(nowTimestamp, _lastCorrectionTimestamp,
                stopwatchFrequency) < PhaseCorrectionIntervalMs)
            return;

        _lastCorrectionTimestamp = nowTimestamp;
        if (Math.Abs(_phaseErrorEmaMs) < 10 || Math.Abs(_phaseErrorEmaMs) >= 100)
            return;
        var correctionMs = Math.Clamp(
            _phaseErrorEmaMs * 0.02, -MaxPhaseCorrectionMs, MaxPhaseCorrectionMs);
        _clockOriginPts100ns += (long)Math.Round(correctionMs * TicksPerMillisecond);
    }

    private bool IsCooldownComplete(long nowTimestamp, long stopwatchFrequency) =>
        _lastRecoveryTimestamp == 0 ||
        TimestampDeltaMilliseconds(nowTimestamp, _lastRecoveryTimestamp,
            stopwatchFrequency) >= ReanchorCooldownMs;

    private long GetTargetPtsLocked(long nowTimestamp, long stopwatchFrequency)
    {
        if (_clockOriginTimestamp == 0) return 0;
        var elapsedSeconds = Math.Max(0, (double)(nowTimestamp - _clockOriginTimestamp) /
                                         stopwatchFrequency);
        return _clockOriginPts100ns + (long)Math.Round(elapsedSeconds * 10_000_000d);
    }

    private void ObserveProgressLocked(long nowTimestamp, long decodedCount, long presentedCount)
    {
        if (decodedCount > _lastDecodedCount && presentedCount == _lastPresentedCount)
        {
            if (_noHandoffStartedTimestamp == 0) _noHandoffStartedTimestamp = nowTimestamp;
        }
        if (presentedCount > _lastPresentedCount)
            _noHandoffStartedTimestamp = 0;
        _lastDecodedCount = decodedCount;
        _lastPresentedCount = presentedCount;
    }

    private void PublishSnapshotLocked(
        long targetPts100ns,
        long oldestPts100ns,
        long newestPts100ns,
        double phaseErrorMs,
        double spanMs,
        long nowTimestamp,
        long stopwatchFrequency = StopwatchFrequency,
        string? recoveryReason = null,
        double recoveryMagnitudeMs = 0)
    {
        var sinceHandoff = _lastHandoffTimestamp == 0
            ? 0
            : TimestampDeltaMilliseconds(nowTimestamp, _lastHandoffTimestamp, stopwatchFrequency);
        _snapshot = new VideoPlaybackClockSnapshot(
            _state, targetPts100ns, oldestPts100ns, newestPts100ns,
            phaseErrorMs, spanMs, sinceHandoff,
            recoveryReason ?? _lastRecoveryReason,
            recoveryReason is null ? _lastRecoveryMagnitudeMs : recoveryMagnitudeMs);
    }

    private void ResetLocked()
    {
        _firstQueuedTimestamp = 0;
        _clockOriginTimestamp = 0;
        _clockOriginPts100ns = 0;
        _underflowStartedTimestamp = 0;
        _noDueStartedTimestamp = 0;
        _lateInputStartedTimestamp = 0;
        _overflowStartedTimestamp = 0;
        _lastOverflowTimestamp = 0;
        _lastCorrectionTimestamp = 0;
        _lastRecoveryTimestamp = 0;
        _lastHandoffTimestamp = 0;
        _lastPresentedPts100ns = 0;
        _lastOverflowCount = 0;
        _lastDecodedCount = 0;
        _lastPresentedCount = 0;
        _noHandoffStartedTimestamp = 0;
        _lastQueueOldestPts100ns = 0;
        _lastQueueNewestPts100ns = 0;
        _lastQueueSpanMs = 0;
        _phaseErrorEmaMs = 0;
        _lastRecoveryReason = null;
        _lastRecoveryMagnitudeMs = 0;
    }

    private static double TimestampDeltaMilliseconds(long end, long start, long frequency) =>
        Math.Max(0, (end - start) * 1000d / frequency);

    private const long StopwatchFrequency = 10_000_000;
}
