namespace Enabot.Tutk;

internal enum SeCaptureDeviceCommand
{
    TakePhoto,
    StartRecording,
    StopRecording
}

internal enum SeDeviceRecordingState
{
    Idle,
    Starting,
    PendingConfirmation,
    Stopping,
    StopPendingConfirmation,
    Unknown
}

internal sealed record SeCaptureCommandResult(
    string OperationId,
    int RobotId,
    int SessionGeneration,
    SeCaptureDeviceCommand Command,
    int? NativeResult,
    string? Error,
    DateTimeOffset OperationCreatedAtUtc)
{
    public bool Submitted => Error is null && NativeResult is >= 0;
}

/// <summary>
/// Coordinates SE-side capture commands on the currently connected TUTK AV
/// session. A successful avSendIOCtrl result means only that the SDK accepted
/// the command; firmware acknowledgement and media-file persistence are not
/// inferred without verified device evidence.
/// </summary>
internal sealed class SeCaptureCoordinator
{
    private sealed record SessionBinding(TutkVideoPlayer Player, int RobotId, int Generation);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private SessionBinding? _binding;
    private SeDeviceRecordingState _recordingState;
    private string? _recordingOperationId;
    private int _recordingRobotId;
    private DateTimeOffset _recordingOperationCreatedAtUtc;
    private Task<SeCaptureCommandResult>? _startTask;
    private Task<SeCaptureCommandResult>? _stopTask;

    public SeDeviceRecordingState RecordingState
    {
        get { lock (_gate) return _recordingState; }
    }

    public bool HasRecordingOperation => RecordingState != SeDeviceRecordingState.Idle;

    public bool CanRequestStop
    {
        get
        {
            lock (_gate)
                return _recordingState is SeDeviceRecordingState.Starting
                    or SeDeviceRecordingState.PendingConfirmation
                    or SeDeviceRecordingState.Stopping
                    or SeDeviceRecordingState.Unknown;
        }
    }

    public bool CanAutoStopCurrentOperation
    {
        get
        {
            lock (_gate)
                return _binding is not null &&
                    (_recordingState is SeDeviceRecordingState.Starting
                        or SeDeviceRecordingState.PendingConfirmation
                        or SeDeviceRecordingState.Stopping);
        }
    }

    public string CreateOperationId() => Guid.NewGuid().ToString("N");

    public void Attach(TutkVideoPlayer player, int robotId)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (robotId <= 0) throw new ArgumentOutOfRangeException(nameof(robotId));

        lock (_gate)
        {
            if (_recordingState != SeDeviceRecordingState.Idle &&
                _recordingRobotId > 0 && _recordingRobotId != robotId)
            {
                // A prior robot's unconfirmed operation must never be
                // carried onto another robot's AV session.
                _recordingState = SeDeviceRecordingState.Idle;
                _recordingOperationId = null;
                _recordingRobotId = 0;
                _recordingOperationCreatedAtUtc = default;
                _startTask = null;
                _stopTask = null;
            }
            if (_binding is { } previous && !ReferenceEquals(previous.Player, player) &&
                _recordingState != SeDeviceRecordingState.Idle)
                _recordingState = SeDeviceRecordingState.Unknown;

            _binding = new SessionBinding(player, robotId, player.SessionGeneration);
        }
    }

    public void Detach(TutkVideoPlayer player)
    {
        lock (_gate)
        {
            if (_binding is not { } binding || !ReferenceEquals(binding.Player, player))
                return;

            _binding = null;
            if (_recordingState != SeDeviceRecordingState.Idle)
                _recordingState = SeDeviceRecordingState.Unknown;
        }
    }

    public Task<SeCaptureCommandResult> TakePhotoAsync(
        string operationId,
        DateTimeOffset? operationCreatedAtUtc = null) =>
        SubmitAsync(
            operationId,
            SeCaptureDeviceCommand.TakePhoto,
            CaptureBinding(),
            operationCreatedAtUtc ?? DateTimeOffset.UtcNow);

    public Task<SeCaptureCommandResult> StartRecordingAsync(
        string operationId,
        DateTimeOffset? operationCreatedAtUtc = null)
    {
        TaskCompletionSource<SeCaptureCommandResult> completion;
        SessionBinding? binding;
        var createdAt = operationCreatedAtUtc ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            binding = _binding;
            if (_recordingState != SeDeviceRecordingState.Idle &&
                _recordingState != SeDeviceRecordingState.StopPendingConfirmation)
                return Task.FromResult(Failure(
                    operationId, binding, SeCaptureDeviceCommand.StartRecording,
                    $"Robot recording state:  {_recordingState}, Check or stop the current recording first.",
                    createdAt));
            if (_recordingState == SeDeviceRecordingState.StopPendingConfirmation)
            {
                // A new explicit start click is allowed after the user has
                // already submitted stop. The previous stop remains
                // unconfirmed; never resend it implicitly.
                _startTask = null;
                _stopTask = null;
            }
            if (binding is null)
                return Task.FromResult(Failure(
                    operationId, null, SeCaptureDeviceCommand.StartRecording,
                    "No active TUTK session.", createdAt));

            completion = new TaskCompletionSource<SeCaptureCommandResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _recordingOperationId = operationId;
            _recordingRobotId = binding.RobotId;
            _recordingOperationCreatedAtUtc = createdAt;
            _recordingState = SeDeviceRecordingState.Starting;
            _startTask = completion.Task;
            _stopTask = null;
        }

        _ = RunStartAsync(binding, operationId, createdAt, completion);
        return completion.Task;
    }

    public Task<SeCaptureCommandResult> StopRecordingAsync(bool allowUnknown = false)
    {
        TaskCompletionSource<SeCaptureCommandResult> completion;
        SessionBinding? binding;
        Task<SeCaptureCommandResult>? startTask;
        string operationId;
        bool stoppingUnknown;

        lock (_gate)
        {
            if (_stopTask is { IsCompleted: false })
                return _stopTask;

            binding = _binding;
            if (_recordingState == SeDeviceRecordingState.Idle)
                return Task.FromResult(Failure(
                    CreateOperationId(), binding, SeCaptureDeviceCommand.StopRecording,
                    "No recording started in this session.", DateTimeOffset.UtcNow));
            if (_recordingState == SeDeviceRecordingState.StopPendingConfirmation)
                return Task.FromResult(Failure(
                    _recordingOperationId ?? CreateOperationId(), binding,
                    SeCaptureDeviceCommand.StopRecording,
                    "Stop sent to SDK . Check the robot for the saved file. No automatic retry.",
                    _recordingOperationCreatedAtUtc));
            if (binding is null)
                return Task.FromResult(Failure(
                    _recordingOperationId ?? CreateOperationId(), null,
                    SeCaptureDeviceCommand.StopRecording,
                    "Recording unconfirmed. Current TUTK session disconnected.",
                    _recordingOperationCreatedAtUtc));
            if (_recordingState == SeDeviceRecordingState.Unknown && !allowUnknown)
                return Task.FromResult(Failure(
                    _recordingOperationId ?? CreateOperationId(), binding,
                    SeCaptureDeviceCommand.StopRecording,
                    "Recording state unknown. Press Stop to confirm.",
                    _recordingOperationCreatedAtUtc));

            operationId = _recordingOperationId ?? CreateOperationId();
            stoppingUnknown = _recordingState == SeDeviceRecordingState.Unknown;
            startTask = _recordingState == SeDeviceRecordingState.Starting ? _startTask : null;
            completion = new TaskCompletionSource<SeCaptureCommandResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _recordingState = SeDeviceRecordingState.Stopping;
            _stopTask = completion.Task;
        }

        _ = RunStopAsync(
            binding, operationId, _recordingOperationCreatedAtUtc,
            startTask, stoppingUnknown, completion);
        return completion.Task;
    }

    private async Task RunStartAsync(
        SessionBinding binding,
        string operationId,
        DateTimeOffset operationCreatedAtUtc,
        TaskCompletionSource<SeCaptureCommandResult> completion)
    {
        var result = await SubmitAsync(
            operationId,
            SeCaptureDeviceCommand.StartRecording,
            binding,
            operationCreatedAtUtc).ConfigureAwait(false);

        lock (_gate)
        {
            if (_recordingOperationId == operationId &&
                _recordingState == SeDeviceRecordingState.Starting)
            {
                _recordingState = result.Submitted
                    ? SeDeviceRecordingState.PendingConfirmation
                    : SeDeviceRecordingState.Idle;
                if (!result.Submitted)
                {
                    _recordingOperationId = null;
                    _recordingRobotId = 0;
                }
            }
        }

        completion.TrySetResult(result);
    }

    private async Task RunStopAsync(
        SessionBinding binding,
        string operationId,
        DateTimeOffset operationCreatedAtUtc,
        Task<SeCaptureCommandResult>? startTask,
        bool stoppingUnknown,
        TaskCompletionSource<SeCaptureCommandResult> completion)
    {
        if (startTask is not null)
        {
            var startResult = await startTask.ConfigureAwait(false);
            if (!startResult.Submitted && !stoppingUnknown)
            {
                var skipped = Failure(
                    operationId, binding, SeCaptureDeviceCommand.StopRecording,
                    "Start was rejected by SDK . No stop sent.",
                    operationCreatedAtUtc);
                FinishStop(operationId, skipped, completion);
                return;
            }
        }

        var result = await SubmitAsync(
            operationId,
            SeCaptureDeviceCommand.StopRecording,
            binding,
            operationCreatedAtUtc).ConfigureAwait(false);
        FinishStop(operationId, result, completion);
    }

    private void FinishStop(
        string operationId,
        SeCaptureCommandResult result,
        TaskCompletionSource<SeCaptureCommandResult> completion)
    {
        lock (_gate)
        {
            if (_recordingOperationId == operationId)
            {
                if (result.Submitted)
                {
                    _recordingState = SeDeviceRecordingState.StopPendingConfirmation;
                }
                else
                {
                    _recordingState = SeDeviceRecordingState.Unknown;
                }
            }
        }

        completion.TrySetResult(result);
    }

    private async Task<SeCaptureCommandResult> SubmitAsync(
        string operationId,
        SeCaptureDeviceCommand command,
        SessionBinding? binding,
        DateTimeOffset operationCreatedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            return Failure(operationId, binding, command, "Operation ID is empty.", operationCreatedAtUtc);
        if (binding is null)
            return Failure(operationId, null, command, "No active TUTK session.", operationCreatedAtUtc);

        await _commandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_binding is not { } current ||
                    !ReferenceEquals(current.Player, binding.Player) ||
                    current.Generation != binding.Generation ||
                    current.RobotId != binding.RobotId)
                    return Failure(operationId, binding, command,
                        "Device changed. Command canceled.",
                        operationCreatedAtUtc);
            }

            var result = await binding.Player.SendSeCaptureCommandAsync(
                operationId,
                operationCreatedAtUtc,
                binding.RobotId,
                binding.Generation,
                command).ConfigureAwait(false);
            return new SeCaptureCommandResult(
                operationId, binding.RobotId, binding.Generation, command,
                result, null, operationCreatedAtUtc);
        }
        catch (Exception exception)
        {
            return Failure(operationId, binding, command, exception.Message, operationCreatedAtUtc);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private SessionBinding? CaptureBinding()
    {
        lock (_gate) return _binding;
    }

    private static SeCaptureCommandResult Failure(
        string operationId,
        SessionBinding? binding,
        SeCaptureDeviceCommand command,
        string error,
        DateTimeOffset operationCreatedAtUtc) => new(
            operationId,
            binding?.RobotId ?? 0,
            binding?.Generation ?? 0,
            command,
            null,
            error,
            operationCreatedAtUtc);
}
