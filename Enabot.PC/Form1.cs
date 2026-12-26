using System.Globalization;
using System.Runtime.InteropServices;

namespace Enabot.PC;

public partial class Form1 : Form
{
    private EnabotApiClient? _apiClient;
    private TutkVideoPlayer? _tutkPlayer;
    private RobotAlbumForm? _robotAlbumForm;
    private TutkNativeApi? _tutkNative;
    private AppSettings _settings = null!;
    private bool _loggedIn;
    private readonly SourceVideoCapture _capture = new(requireAudio: true);
    private readonly SeCaptureCoordinator _seCaptureCoordinator = new();
    private readonly WindowsAudioPlayback _audioPlayback = new();
    private bool _audioUiBusy;
    private bool _suppressAudioUi;
    private bool _tutkStreamAvailable;
    private bool _albumOpening;
    private bool _captureBusy;
    private bool _closing;
    private bool _closeReady;
    private Task? _snapshotTask;
    private Task? _captureActionTask;
    private string? _localRecordingOperationId;
    private readonly System.Windows.Forms.Timer _diagnosticTimer = null!;
    private readonly System.Windows.Forms.Timer _movementTimer = null!;
    private readonly TutkKeyboardMotionState _keyboardMotion = new();
    private (float Ly, float Rx) _lastKeyboardAxes;
    private readonly MovementKeyMessageFilter _movementKeyFilter = null!;
    private int _diagnosticPollPending;
    private bool _keyboardMotionArmed;
    private bool _lastMotionUsedSingleJoystick;
    private bool _suppressKeyboardUi;
    private bool _uiBusy;
    private bool _movementQueueFailureLogged;
    private long _movementInputVersion;
    private bool _autonomousActionActive;
    private bool _returnActionActive;
    private Task<bool>? _pendingMovementAction;
    private CancellationTokenSource? _movementActionCancellation;
    private TutkSessionInfoSnapshot? _tutkSessionInfo;
    private TutkVideoReceiveStats? _tutkReceiveStats;
    private TutkNativeVideoDiagnostics? _nativeVideoDiagnostics;
    private double _paintedFps;
    private readonly TutkVideoPipeline _videoPipeline = new();
    private string _videoDiagnosticStatus = "Disconnected";

    public Form1()
    {
        InitializeComponent();
        if (System.ComponentModel.LicenseManager.UsageMode == System.ComponentModel.LicenseUsageMode.Designtime) return;
        _virtualJoystick.AxesChanged += VirtualJoystick_AxesChanged;
        _videoPipeline.FrameSink = videoView.TrySubmitFrame;
        _movementKeyFilter = new MovementKeyMessageFilter(this);
        Application.AddMessageFilter(_movementKeyFilter);
        _settings = AppSettings.Load();
        _videoPipeline.Configure(_settings);
        cmbRegion.Items.AddRange(AccountRegion.All);
        cmbRegion.Enter += InputControl_Enter;
        cmbRegion.SelectedItem = AccountRegion.Resolve(_settings.LoginRegion);
        cmbRegion.SelectedIndexChanged += AccountRegionChanged;
        Load += Form1_Load;
        FormClosing += Form1_FormClosing;
        Deactivate += Form1_Deactivate;
        btnLogin.Click += btnLogin_Click;
        btnConnect.Click += btnConnect_Click;
        btnRobotAlbum.Click += btnRobotAlbum_Click;
        btnSettings.Click += btnSettings_Click;
        btnSnapshot.Click += btnSnapshot_Click;
        btnRecord.Click += btnRecord_Click;
        chkKeyboardControl.CheckedChanged += ChkKeyboardControl_CheckedChanged;
        btnMotionStop.Click += async (_, _) => await StopMovementManuallyAsync();
        btnActionReturn.Click += (_, _) => SendMovementAction(40154, "Dock");
        txtAccount.Enter += InputControl_Enter;
        txtPassword.Enter += InputControl_Enter;
        cmbRobots.Enter += InputControl_Enter;
        _capture.RecordingEnded += Capture_RecordingEnded;
        chkListen.CheckedChanged += (_, _) =>
        {
            _audioPlayback.SetEnabled(chkListen.Checked && _tutkStreamAvailable);
            if (!_suppressAudioUi) AppendLog(chkListen.Checked
                ? "Listening on. Recordings include audio." : "Listening off. Recordings still include audio.");
        };
        chkTalk.CheckedChanged += ChkTalk_CheckedChanged;
        _audioPlayback.Failed += error => AudioUiError("Playback failed. Recording continues.", error, false);
        _videoPipeline.Failed += TutkNativeVideo_Failed;
        _videoPipeline.Info += TutkNativeVideo_Info;
        _diagnosticTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _diagnosticTimer.Tick += DiagnosticTimer_Tick;
        _diagnosticTimer.Start();
        // Recover a missed key-up; active-frame repeats are handled by the RDT writer.
        _movementTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _movementTimer.Tick += MovementTimer_Tick;
        _movementTimer.Start();
        UpdateMovementControls();
        LoadTutkSdkAtStartup();
    }

    private void LoadTutkSdkAtStartup()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_settings.TutkLicense))
            {
                AppendLog("Enter your license_key in Settings to enable live video.");
                return;
            }
            _tutkNative = TutkNativeApi.Load(_settings);
            _tutkNative.Initialize();
            AppendLog("TUTK SDK ready. Select a robot with valid TUTK credentials.");
            if (_tutkNative.DiagnosticLogPath.Length > 0) AppendLog("Diagnostic log: " + _tutkNative.DiagnosticLogPath);
        }
        catch (Exception exception)
        {
            _tutkNative?.Dispose();
            _tutkNative = null;
            AppendLog("TUTK SDK unavailable: " + FormatException(exception));
        }
    }

    private async void Form1_Load(object? sender, EventArgs e)
    {
        try
        {
            AppendLog("Player ready.");
            if (string.IsNullOrWhiteSpace(_settings.BodyEncryptKeyS2) ||
                string.IsNullOrWhiteSpace(_settings.AccessKeySecretS2))
            {
                SetStatus("Setup required");
                AppendLog("Open Settings and enter bodyEncryptKeyS2, accessKeySecretS2, license_key and iotc_auth_key.");
                return;
            }
            await TryRestoreCachedLoginAsync();
        }
        catch (Exception exception)
        {
            AppendLog("Could not restore sign-in: " + FormatException(exception));
            SetStatus("Signed out");
        }
    }

    private async void btnLogin_Click(object? sender, EventArgs e)
    {
        if (btnLogin.Enabled == false) return;

        SetBusy(true);
        try
        {
            await StopTutkAsync();
            _apiClient?.Dispose();
            _apiClient = null;
            _loggedIn = false;
            _apiClient = new EnabotApiClient(_settings);
            AppendLog("Signing in…");
            var login = await _apiClient.LoginAsync(txtAccount.Text, txtPassword.Text);
            _loggedIn = true;
            btnConnect.Enabled = true;
            SetStatus("Signed in");
            AppendLog(string.IsNullOrWhiteSpace(login.UserId)
                ? "Signed in."
                : "Signed in. User ID: " + SensitiveDataMasker.MaskIdentifier(login.UserId));
            await LoadRobotsAsync(failOnError: false);
        }
        catch (Exception exception)
        {
            _loggedIn = false;
            btnConnect.Enabled = false;
            SetStatus("Sign-in failed");
            AppendLog(FormatException(exception));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task TryRestoreCachedLoginAsync()
    {
        SetBusy(true);
        try
        {
            var client = new EnabotApiClient(_settings);
            if (!client.TryRestoreCachedSession(
                    expectedAccount: null,
                    out var cachedAccount))
            {
                client.Dispose();
                return;
            }

            _apiClient = client;
            txtAccount.Text = cachedAccount;
            _loggedIn = true;
            btnConnect.Enabled = true;
            SetStatus("Restoring session…");
            AppendLog("Checking saved session…");

            try
            {
                await LoadRobotsAsync(failOnError: true);
                SetStatus("Session restored");
                AppendLog("Saved session verified. ");
            }
            catch (EnabotSessionExpiredException)
            {
                client.ClearCachedSession();
                client.Dispose();
                _apiClient = null;
                _loggedIn = false;
                btnConnect.Enabled = false;
                SetStatus("Signed out");
                AppendLog("Session expired. Sign in again. ");
            }
            catch (Exception exception)
            {
                // Keep the cache for a later retry when the failure is a timeout,
                // DNS error or another transient network problem.
                AppendLog("Session restored but robot list unavailable: " + FormatException(exception));
                AppendLog("Try again later or sign in again. ");
                SetStatus("Saved session");
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task LoadRobotsAsync(bool failOnError)
    {
        var api = _apiClient
                  ?? throw new InvalidOperationException("API Client unavailable. ");
        cmbRobots.Items.Clear();
        cmbRobots.Items.Add("Loading robots…");
        cmbRobots.SelectedIndex = 0;
        cmbRobots.Visible = true;
        cmbRobots.Enabled = false;
        btnConnect.Enabled = false;

        try
        {
            var robots = await api.GetRobotsAsync();
            cmbRobots.Items.Clear();
            if (robots.Count == 0)
            {
                cmbRobots.Items.Add("No robots available");
                cmbRobots.SelectedIndex = 0;
                btnConnect.Enabled = false;
                AppendLog("No robots found. Missing TUTK credentials.");
                return;
            }

            AppendLog($"Loaded {robots.Count} robots:");
            foreach (var robot in robots)
            {
                cmbRobots.Items.Add(robot);
                AppendLog($"  {robot}, model={robot.Model}, version={robot.MachineVersion}, state={robot.State}, transport={robot.VideoTransport}");
            }

            cmbRobots.SelectedIndex = 0;
            cmbRobots.Visible = true;
            btnConnect.Enabled = true;
            AppendLog("Selected: " + robots[0]);
        }
        catch (Exception exception)
        {
            cmbRobots.Items.Clear();
            cmbRobots.Items.Add("Robot list unavailable");
            cmbRobots.SelectedIndex = 0;
            cmbRobots.Visible = true;
            btnConnect.Enabled = false;
            AppendLog("Could not load robots: " + FormatException(exception));
            AppendLog("Sign in again or retry later. TUTK requires complete robot details.");
            if (failOnError)
                throw;
        }
    }

    private async void btnConnect_Click(object? sender, EventArgs e)
    {
        if (_apiClient is null || !_loggedIn)
        {
            AppendLog("Sign in first. ");
            return;
        }

        if (!cmbRobots.Visible || cmbRobots.SelectedItem is not EnabotRobot robot)
        {
            AppendLog("Select a robot. Its ID alone cannot start a TUTK session.");
            return;
        }

        SetBusy(true);
        try
        {
            await StartTutkAsync(robot);
        }
        catch (Exception exception)
        {
            SetStatus("Video connection failed");
            AppendLog(FormatException(exception));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void btnRobotAlbum_Click(object? sender, EventArgs e)
    {
        if (_robotAlbumForm is { IsDisposed: false } existing)
        {
            existing.BringToFront();
            existing.Activate();
            return;
        }
        if (_albumOpening || !_tutkStreamAvailable ||
            _tutkPlayer is not { } player ||
            cmbRobots.SelectedItem is not EnabotRobot robot)
            return;

        _albumOpening = true;
        UpdateRobotAlbumButton();
        try
        {
            var form = new RobotAlbumForm(
                robot,
                cancellationToken => player.OpenSeMediaSessionAsync(
                    robot.RobotId, cancellationToken));
            _robotAlbumForm = form;
            form.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_robotAlbumForm, form))
                    _robotAlbumForm = null;
                UpdateRobotAlbumButton();
            };
            form.Show(this);
            AppendLog($"Opened {robot} album on TUTK channel 4, live video continues.");
        }
        catch (Exception exception)
        {
            AppendLog("Could not open album: " + FormatException(exception));
            _robotAlbumForm = null;
        }
        finally
        {
            _albumOpening = false;
            UpdateRobotAlbumButton();
        }
    }

    private async Task StartTutkAsync(EnabotRobot robot)
    {
        if (string.IsNullOrWhiteSpace(robot.Udid))
            throw new InvalidOperationException($"{robot} has no UDID. Cannot start a TUTK session. Check that robots/robot returned complete details.");
        if (string.IsNullOrWhiteSpace(robot.Account) || string.IsNullOrWhiteSpace(robot.Password))
            throw new InvalidOperationException($"{robot} has no TUTK token identity/value (or compatible account/pwd), cannot start video.");

        var keyboardControlRequested = chkKeyboardControl.Checked;
        await StopTutkAsync();
        SetKeyboardCheckbox(keyboardControlRequested);
        ResetConnectionDiagnostics("TUTK connecting…");
        _videoPipeline.Configure(_settings);
        var native = _tutkNative
            ?? throw new InvalidOperationException("Check license_key in Settings and the x64 DLLs in libs.");
        var options = TutkConnectionOptions.FromSettings(_settings);
        var player = new TutkVideoPlayer(native, options, _settings);
        player.PipelineSnapshotProvider = _videoPipeline.GetPipelineSnapshot;
        player.FrameReceived += TutkPlayer_FrameReceived;
        player.AudioReceived += TutkPlayer_AudioReceived;
        player.AudioReceiveFailed += error =>
        {
            if (!ReferenceEquals(_tutkPlayer, player)) return;
            _capture.InvalidateAudio();
            _ = _capture.StopRecordingAsync();
            AudioUiError("Robot audio failed. Recording stopped to prevent a missing audio track.", error, false, player);
        };
        player.TalkFailed += error => AudioUiError("Microphone failed", error, true, player);
        player.SessionInfoAvailable += TutkPlayer_SessionInfoAvailable;
        player.StatsUpdated += TutkPlayer_StatsUpdated;
        player.Failed += exception => TutkPlayer_Failed(player, exception);
        _tutkPlayer = player;

        try
        {
            _videoPipeline.StartSession(player.SessionGeneration);
            videoView.SetSession(player.SessionGeneration);
            SetStatus("Connecting to TUTK video…");
            AppendLog($"{robot} using TUTK/P2P video: channel={options.Channel}, textEncoding={options.TextEncodingName}.");
            await player.StartAsync(robot);
            _seCaptureCoordinator.Attach(player, robot.RobotId);
            _tutkStreamAvailable = true;
            _movementQueueFailureLogged = false;
            _audioPlayback.SetEnabled(chkListen.Checked);
            if (chkKeyboardControl.Checked)
                TryArmKeyboardControl();
            UpdateCaptureButtons();
            UpdateMovementControls();
            SetStatus("TUTK connecting");
            _videoDiagnosticStatus = "TUTK receiving video";
            UpdateConnectionDiagnostics();
            AppendLog("TUTK session ready. Waiting for video…");
            if (!player.SupportsSeMedia)
                AppendLog("This AVAPIs.dll does not export avSendFrameData. album unavailable.");
            if (!player.SupportsMovement)
                AppendLog("This RDT control unavailable. Motion disabled.");
        }
        catch
        {
            await StopTutkAsync();
            SetKeyboardCheckbox(keyboardControlRequested);
            throw;
        }
    }

    private void TutkPlayer_FrameReceived(TutkVideoFrame frame)
    {
        if (_tutkPlayer?.SessionGeneration != frame.SessionGeneration) return;
        _capture.Submit(frame.Data, frame.ValidLength, frame.CodecId, frame.IsKeyFrame, frame.ReceivedTimestamp);
        _videoPipeline.SubmitFrame(frame);
    }


    private void TutkPlayer_Failed(TutkVideoPlayer player, Exception exception)
    {
        if (!ReferenceEquals(_tutkPlayer, player)) return;
        _audioPlayback.SetEnabled(false);
        _ = Task.Run(async () => { try { await player.SetTalkEnabledAsync(false); } catch { } });
        _ = _capture.StopRecordingAsync();
        _seCaptureCoordinator.Detach(player);
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(_tutkPlayer, player)) return;
                _suppressAudioUi = true; chkTalk.Checked = false; _suppressAudioUi = false;
                ResetMovementControl(disarmKeyboard: true, sendStop: true, reason: "tutk_failure");
                _tutkStreamAvailable = false;
                UpdateCaptureButtons();
                if (_robotAlbumForm is { } album)
                    _ = album.ShutdownAsync();
                _videoDiagnosticStatus = "receive failed";
                UpdateConnectionDiagnostics();
                SetStatus("TUTK video reception failed");
                AppendLog("TUTK video reception failed: " + FormatException(exception));
            }));
        }
        catch
        {
            // The form may already be closing.
        }
    }

    private async Task StopTutkAsync()
    {
        var album = _robotAlbumForm;
        _robotAlbumForm = null;
        if (album is not null)
        {
            try
            {
                await album.ShutdownAsync();
                AppendLog("Album closed. The file channel closes with the stream.");
            }
            catch (Exception exception)
            {
                AppendLog("Could not close album: " + FormatException(exception));
            }
        }

        if (_captureActionTask is { IsCompleted: false } captureAction)
        {
            try
            {
                await captureAction.WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (TimeoutException)
            {
                AppendLog("Snapshot/recording timed out. Verify device files.");
            }
            catch (Exception exception)
            {
                AppendLog("Snapshot/recording failed during shutdown: " + FormatException(exception));
            }
        }

        var preserveReturnAction = _returnActionActive;
        var pendingAction = _pendingMovementAction;
        var player = _tutkPlayer;
        if (preserveReturnAction && pendingAction is not null)
        {
            try
            {
                var sent = await pendingAction.WaitAsync(TimeSpan.FromSeconds(5));
                AppendLog(sent
                    ? "Docking command sent. Docking will continue after exit."
                    : "Could not send docking command. ");
            }
            catch (TimeoutException)
            {
                AppendLog("Docking timed out. Skipping neutral input to preserve docking. ");
            }
            catch (Exception exception)
            {
                AppendLog("Docking failed during shutdown: " + FormatException(exception));
            }
        }
        else if (!preserveReturnAction)
        {
            _movementActionCancellation?.Cancel();
        }

        Task<CaptureResult?>? localCaptureStopTask = null;

        ResetMovementControl(disarmKeyboard: true, sendStop: false);
        _audioPlayback.SetEnabled(false);
        _suppressAudioUi = true;
        chkTalk.Checked = false;
        _suppressAudioUi = false;
        try
        {
            if (player is not null)
            {
                if (!preserveReturnAction)
                {
                    try
                    {
                        var stopped = await PublishNeutralStateAsync(player, "session_stop")
                            .WaitAsync(TimeSpan.FromSeconds(2));
                        AppendLog(stopped
                            ? "Stop acknowledged."
                            : "Stop unconfirmed. Check the robot. ");
                    }
                    catch (TimeoutException)
                    {
                        AppendLog("Stop timed out. Check the robot. Closing TUTK session.");
                    }
                }
                else AppendLog("Docking in progress. Skipping neutral input.");
            }

            // Start both sides of capture teardown before waiting for either.
            // Keep the original player binding alive until the SE stop has
            // either been submitted or the bounded wait expires.
            localCaptureStopTask = _capture.StopRecordingAsync();
            if (player is not null && _seCaptureCoordinator.CanAutoStopCurrentOperation)
            {
                var deviceStopTask = _seCaptureCoordinator.StopRecordingAsync();
                try
                {
                    var result = await deviceStopTask.WaitAsync(TimeSpan.FromSeconds(3));
                    LogSeCaptureResult(result, "Stop robot recording on exit");
                }
                catch (TimeoutException)
                {
                    AppendLog("Stop recording timed out. Check the robot.");
                }
                catch (Exception exception)
                {
                    AppendLog("Could not stop robot recording: " + FormatException(exception));
                }
            }
            else if (_seCaptureCoordinator.RecordingState is
                SeDeviceRecordingState.Unknown or SeDeviceRecordingState.StopPendingConfirmation)
            {
                AppendLog("Recording status unknown. Stop command already sent.");
            }

            _tutkStreamAvailable = false;
            UpdateCaptureButtons();
            UpdateMovementControls();
            player = Interlocked.Exchange(ref _tutkPlayer, null);
            if (player is not null)
            {
                _seCaptureCoordinator.Detach(player);
                UpdateCaptureButtons();
                player.FrameReceived -= TutkPlayer_FrameReceived;
                player.AudioReceived -= TutkPlayer_AudioReceived;
                await Task.Run(player.Dispose);
            }
        }
        finally
        {
            // Persist capture data even if an SDK teardown call fails.
            try
            {
                if (localCaptureStopTask is not null)
                    await localCaptureStopTask;
                else
                    await _capture.StopRecordingAsync();
            }
            catch (Exception exception)
            {
                AppendLog("Local recording close/flush failed: " + FormatException(exception));
            }
            _capture.ResetSession();
            videoView.SetSession(null);
            _videoPipeline.StopSession();
            ResetConnectionDiagnostics("Disconnected");
            _returnActionActive = false;
            _autonomousActionActive = false;
            _pendingMovementAction = null;
            _movementActionCancellation?.Dispose();
            _movementActionCancellation = null;
            UpdateMovementControls();
            UpdateCaptureButtons();
        }
    }

    private void TutkNativeVideo_Failed(Exception exception)
    {
        try
        {
            BeginInvoke(new Action(() =>
            {
                _videoDiagnosticStatus = "Decoder failed";
                UpdateConnectionDiagnostics();
                AppendLog("FFmpeg Video pipeline failed: " + FormatException(exception));
            }));
        }
        catch
        {
            // The form may already be closing.
        }
    }

    private void TutkNativeVideo_Info(string message)
    {
        try
        {
            BeginInvoke(new Action(() => AppendLog(message)));
        }
        catch
        {
            // The form may already be closing.
        }
    }

    private void TutkPlayer_SessionInfoAvailable(TutkSessionInfoSnapshot info)
    {
        try
        {
            BeginInvoke(new Action(() =>
            {
                _tutkSessionInfo = info;
                UpdateConnectionDiagnostics();
                AppendLog(
                    $"TUTK Connection: {info.ConnectionType}, peer={info.RemoteEndpoint}, " +
                    $"SDK mode={info.Mode}, relayType={info.RelayType}, NAT={info.LocalNatType}/{info.RemoteNatType}. ");
            }));
        }
        catch
        {
            // The form may already be closing.
        }
    }

    private void TutkPlayer_StatsUpdated(TutkVideoReceiveStats stats)
    {
        try
        {
            BeginInvoke(new Action(() =>
            {
                _tutkReceiveStats = stats;
                UpdateConnectionDiagnostics();
            }));
        }
        catch
        {
            // The form may already be closing.
        }
    }

    private void DiagnosticTimer_Tick(object? sender, EventArgs e)
    {
        UpdateCaptureButtons();
        UpdateMovementControls();
        PollVideoDiagnostics();
    }

    private void UpdateMovementControls()
    {
        var enabled = !_closing && !_uiBusy && _tutkStreamAvailable &&
                      _tutkPlayer?.SupportsMovement == true;
        var manualEnabled = enabled && !_autonomousActionActive;
        chkKeyboardControl.Enabled = manualEnabled;
        _virtualJoystick.Visible = manualEnabled && _keyboardMotionArmed;
        btnMotionStop.Enabled = enabled;
        btnActionReturn.Enabled = manualEnabled;
    }

    private void ChkKeyboardControl_CheckedChanged(object? sender, EventArgs e)
    {
        if (_suppressKeyboardUi) return;
        if (chkKeyboardControl.Checked)
        {
            if (!TryArmKeyboardControl())
            {
                SetKeyboardCheckbox(false);
                return;
            }
        }
        else
        {
            ResetMovementControl(disarmKeyboard: true, sendStop: true, reason: "keyboard_control_off");
            AppendLog("Keyboard and joystick disabled.");
        }
        UpdateMovementControls();
    }

    private bool TryArmKeyboardControl()
    {
        if (!_tutkStreamAvailable || _tutkPlayer?.SupportsMovement != true ||
            _closing || _autonomousActionActive)
            return false;

        _keyboardMotion.ClearAndSuppressUntilReleased(GetPhysicallyDownMovementKeys());
        _keyboardMotionArmed = true;
        AppendLog("Controls enabled. Use WASD or drag the joystick. Release to stop.");
        return true;
    }

    private bool HandleMovementKeyMessage(ref Message message)
    {
        if (!TryMapMovementKey(message.WParam, out var key)) return false;

        var isDown = message.Msg is MovementKeyMessageFilter.WmKeyDown or
            MovementKeyMessageFilter.WmSysKeyDown;
        return HandleMovementKeyInput(key, isDown);
    }

    private bool HandleMovementKeyInput(TutkMovementKey key, bool isDown)
    {
        if (!isDown)
        {
            var wasTracked = _keyboardMotion.IsTrackedOrSuppressed(key);
            if (_keyboardMotion.SetKey(key, isDown: false) && _keyboardMotionArmed &&
                _tutkStreamAvailable)
                PublishCurrentMotion("key_up");
            return wasTracked;
        }

        if (_virtualJoystick.IsDragging) return true;

        // Consume repeats for a held or suppressed key so a post-stop key repeat
        // cannot re-arm movement before the physical key-up is observed.
        if (_keyboardMotion.IsTrackedOrSuppressed(key)) return true;
        if (!_keyboardMotionArmed || !_tutkStreamAvailable || _closing ||
            _autonomousActionActive || IsTextEntryFocused() ||
            Control.ModifierKeys != Keys.None)
            return false;

        if (_keyboardMotion.SetKey(key, isDown: true))
            PublishCurrentMotion("key_down");
        return true;
    }

    private void MovementTimer_Tick(object? sender, EventArgs e)
    {
        var physicallyDown = GetPhysicallyDownMovementKeys();
        var physicalSet = physicallyDown.ToHashSet();
        var changed = false;

        // Reconcile physical key state if focus changes between key-down and key-up.
        if (!_virtualJoystick.IsDragging && _keyboardMotionArmed && _tutkStreamAvailable && !_closing &&
            !_autonomousActionActive && !IsTextEntryFocused() &&
            Control.ModifierKeys == Keys.None)
        {
            foreach (var key in physicallyDown)
                if (!_keyboardMotion.IsTrackedOrSuppressed(key))
                    changed |= _keyboardMotion.SetKey(key, isDown: true);
        }

        foreach (var key in Enum.GetValues<TutkMovementKey>())
            if (_keyboardMotion.IsPressed(key) && !physicalSet.Contains(key))
                changed |= _keyboardMotion.SetKey(key, isDown: false);
        _keyboardMotion.ObservePhysicalKeys(physicallyDown);
        if (_virtualJoystick.IsDragging || _closing ||
            !_keyboardMotionArmed || !_tutkStreamAvailable)
            return;

        // Refresh the ramp even while the held keys are unchanged. Comparing the
        // output also sends the final step to full amplitude exactly once.
        var axes = _keyboardMotion.GetAxes();
        if (changed || axes != _lastKeyboardAxes)
            PublishCurrentMotion(changed ? "keyboard_poll" : "keyboard_turn_ramp", axes);
    }

    private void PublishCurrentMotion(string reason, (float Ly, float Rx)? sampledAxes = null)
    {
        var (move, turn) = _keyboardMotion.GetSemanticAxes();
        var axes = sampledAxes ?? _keyboardMotion.GetAxes();
        _lastKeyboardAxes = axes;
        if (!PublishMotionState(axes.Ly, axes.Rx, reason, move, turn, singleJoystick: false))
            HandleMotionQueueFailure();
    }

    private void VirtualJoystick_AxesChanged(float x, float y)
    {
        if (!_keyboardMotionArmed || !_tutkStreamAvailable || _closing || _uiBusy || _autonomousActionActive)
            return;

        _keyboardMotion.ClearAndSuppressUntilReleased(GetPhysicallyDownMovementKeys());
        _lastKeyboardAxes = default;
        var (ly, rx) = TutkMovementProtocol.ScaleAxes(y, x);
        if (!PublishMotionState(ly, rx, "joystick", singleJoystick: true))
            HandleMotionQueueFailure();
    }

    private void HandleMotionQueueFailure()
    {
        if (_keyboardMotionArmed && _tutkStreamAvailable && !_movementQueueFailureLogged)
        {
            _movementQueueFailureLogged = true;
            AppendLog("Could not queue motion in TUTK RDT queue. Verify that the robot stopped.");
            ResetMovementControl(disarmKeyboard: true, sendStop: false, reason: "movement_queue_failure");
        }
    }

    private bool PublishMotionState(
        float ly, float rx, string reason = "state_change", int? move = null, int? turn = null,
        bool? singleJoystick = null)
    {
        var player = _tutkPlayer;
        if (!_tutkStreamAvailable || player is null) return false;
        var version = NextMovementInputVersion();
        var useSingleJoystick = singleJoystick ?? _lastMotionUsedSingleJoystick;
        var queued = player.QueueManualControl(ly, rx, version, useSingleJoystick);
        if (queued)
        {
            _lastMotionUsedSingleJoystick = useSingleJoystick;
        }
        var keySnapshot = string.Concat(_keyboardMotion.GetPressedKeys().Select(key => key.ToString()));
        AppendLog($"Motion: reason={reason} keys={keySnapshot} move={move ?? 0} turn={turn ?? 0} " +
                  $"ly={ly:F2} rx={rx:F2} inputVersion={version} queued={queued}.");
        return queued;
    }

    private async Task<bool> PublishNeutralStateAsync(TutkVideoPlayer player, string reason)
    {
        var version = NextMovementInputVersion();
        var queued = player.QueueManualControlAsync(0, 0, version, _lastMotionUsedSingleJoystick);
        AppendLog($"Motion: reason={reason} keys= move=0 turn=0 ly=0.00 rx=0.00 " +
                  $"inputVersion={version} queued={!queued.IsCompleted || queued.Result}.");
        var sent = await queued;
        return sent;
    }

    private long NextMovementInputVersion() => Interlocked.Increment(ref _movementInputVersion);

    private async void SendMovementAction(int command, string name)
    {
        var player = _tutkPlayer;
        if (!_tutkStreamAvailable || player is null || _autonomousActionActive || _closing) return;

        var cancellation = new CancellationTokenSource();
        _movementActionCancellation = cancellation;
        _virtualJoystick.CancelDrag();
        _keyboardMotion.ClearAndSuppressUntilReleased(GetPhysicallyDownMovementKeys());
        _keyboardMotionArmed = false;
        SetKeyboardCheckbox(false);
        _autonomousActionActive = true;
        _returnActionActive = true;

        UpdateMovementControls();

        var sendTask = SendMovementActionSequenceAsync(player, command, cancellation.Token);
        _pendingMovementAction = sendTask;
        try
        {
            var sent = await sendTask;
            if (sent)
            {
                AppendLog($"Docking sent: {name} ({command}). Waiting for device action. Press Stop to cancel.");
            }
            else
            {
                AppendLog($"Could not write motion to TUTK RDT queue: {name} ({command}).");
            }
        }
        catch (TimeoutException)
        {
            AppendLog($"Command timed out: {name} ({command}). Controls locked. Press Stop to stop the robot.");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            AppendLog($"Command failed: {name} ({command}): {FormatException(exception)}");
        }
        finally
        {
            CleanupMovementAction(sendTask, cancellation);
        }
    }

    private void CleanupMovementAction(Task<bool> task, CancellationTokenSource cancellation)
    {
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    CleanupMovementAction(completed, cancellation);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        Interlocked.CompareExchange(ref _pendingMovementAction, null, task);
        if (ReferenceEquals(
                Interlocked.CompareExchange(ref _movementActionCancellation, null, cancellation),
                cancellation))
            cancellation.Dispose();
    }

    private async Task<bool> SendMovementActionSequenceAsync(
        TutkVideoPlayer player, int command, CancellationToken cancellationToken)
    {
        // Android sends Dock directly. Avoid taking manual control just to release it.
        var idle = player.IdleInputVersion;
        if (idle is null)
        {
            var version = NextMovementInputVersion();
            if (!await player.QueueManualControlAsync(0, 0, version, _lastMotionUsedSingleJoystick)
                    .WaitAsync(cancellationToken)) return false;
            idle = version;
            // Separate the last manual stop from the autonomous command.
            await Task.Delay(200, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        AppendLog($"Dock: command={command}, idle input version={idle}.");
        return await player.QueueMovementActionAsync(command, idle.Value).WaitAsync(cancellationToken);
    }

    private async Task StopMovementManuallyAsync()
    {
        var pendingAction = _pendingMovementAction;
        _movementActionCancellation?.Cancel();
        _returnActionActive = false;
        _autonomousActionActive = false;
        ResetMovementControl(disarmKeyboard: true, sendStop: false);

        var player = _tutkPlayer;
        Task<bool>? stopTask = null;
        if (_tutkStreamAvailable && player is not null)
            stopTask = PublishNeutralStateAsync(player, "user_stop");

        if (pendingAction is not null)
        {
            try { await pendingAction.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { AppendLog("Cancellation timed out. Stop sent."); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { AppendLog("Motion error: " + FormatException(exception)); }
        }

        try
        {
            var stopped = stopTask is not null &&
                await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
            AppendLog(stopped
                ? "Stop sent with three neutral frames."
                : "Stop unconfirmed. Check the robot.");
        }
        catch (TimeoutException) { AppendLog("Stop timed out. Check the robot."); }
        catch (Exception exception) { AppendLog("Stop failed. Check the robot: " + FormatException(exception)); }
        UpdateMovementControls();
    }

    private void ResetMovementControl(
        bool disarmKeyboard, bool sendStop, string reason = "forced_stop")
    {
        _virtualJoystick.CancelDrag();
        _keyboardMotion.ClearAndSuppressUntilReleased(GetPhysicallyDownMovementKeys());
        _lastKeyboardAxes = default;
        if (sendStop)
        {
            if (_returnActionActive)
                AppendLog("Docking continues. Skipping neutral input.");
            else
            {
                _movementActionCancellation?.Cancel();
                if (_tutkStreamAvailable && !PublishMotionState(0, 0, reason))
                    AppendLog("Could not send stop to TUTK RDT queue. Check the robot.");
            }
        }

        if (disarmKeyboard)
        {
            _keyboardMotionArmed = false;
            SetKeyboardCheckbox(false);
        }
        UpdateMovementControls();
    }

    private void SetKeyboardCheckbox(bool isChecked)
    {
        if (chkKeyboardControl.Checked == isChecked) return;
        _suppressKeyboardUi = true;
        chkKeyboardControl.Checked = isChecked;
        _suppressKeyboardUi = false;
    }

    private static bool TryMapMovementKey(nint wParam, out TutkMovementKey key)
    {
        switch ((Keys)wParam.ToInt32())
        {
            case Keys.W: key = TutkMovementKey.W; return true;
            case Keys.A: key = TutkMovementKey.A; return true;
            case Keys.S: key = TutkMovementKey.S; return true;
            case Keys.D: key = TutkMovementKey.D; return true;
            default: key = default; return false;
        }
    }

    private static HashSet<TutkMovementKey> GetPhysicallyDownMovementKeys()
    {
        var keys = new HashSet<TutkMovementKey>();
        foreach (var key in Enum.GetValues<TutkMovementKey>())
        {
            var virtualKey = key switch
            {
                TutkMovementKey.W => 0x57,
                TutkMovementKey.A => 0x41,
                TutkMovementKey.S => 0x53,
                TutkMovementKey.D => 0x44,
                _ => 0
            };
            if ((GetAsyncKeyState(virtualKey) & 0x8000) != 0) keys.Add(key);
        }
        return keys;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private sealed class MovementKeyMessageFilter(Form1 owner) : IMessageFilter
    {
        public const int WmKeyDown = 0x0100;
        public const int WmKeyUp = 0x0101;
        public const int WmSysKeyDown = 0x0104;
        public const int WmSysKeyUp = 0x0105;

        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg is not (WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp))
                return false;
            if (owner.IsDisposed || !owner.IsHandleCreated || message.HWnd == nint.Zero ||
                (message.HWnd != owner.Handle && !IsChild(owner.Handle, message.HWnd)))
                return false;
            return owner.HandleMovementKeyMessage(ref message);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsChild(nint parent, nint child);
    }

    private bool IsTextEntryFocused()
    {
        for (Control? control = ActiveControl; control is not null; control = control.Parent)
            if (control is TextBoxBase or ComboBox or NumericUpDown)
                return true;
        return false;
    }

    private void InputControl_Enter(object? sender, EventArgs e) =>
        ResetMovementControl(disarmKeyboard: true, sendStop: true, reason: "text_input_focus");

    private void Form1_Deactivate(object? sender, EventArgs e) =>
        ResetMovementControl(disarmKeyboard: true, sendStop: true, reason: "window_deactivate");

    private void UpdateCaptureButtons()
    {
        var localRecording = _capture.IsRecording;
        var remoteMayBeRecording = _seCaptureCoordinator.CanRequestStop;
        var remoteStopPending = _seCaptureCoordinator.RecordingState ==
            SeDeviceRecordingState.StopPendingConfirmation;
        btnSnapshot.Enabled = !_closing && !_captureBusy && _tutkStreamAvailable;
        btnRecord.Enabled = !_closing && !_captureBusy && (_tutkStreamAvailable || localRecording);
        chkListen.Enabled = !_closing && _tutkStreamAvailable;
        chkTalk.Enabled = !_closing && !_audioUiBusy && _tutkStreamAvailable;
        UpdateRobotAlbumButton();
        btnRecord.Text = localRecording
            ? "Stop rec."
            : remoteMayBeRecording
                ? "Stop rec."
                : remoteStopPending ? "Record" : "Record";
        btnRecord.ForeColor = localRecording || remoteMayBeRecording
            ? Color.Red
            : remoteStopPending ? Color.DarkGoldenrod : SystemColors.ControlText;
    }

    private void UpdateRobotAlbumButton()
    {
        if (btnRobotAlbum is null || btnRobotAlbum.IsDisposed)
            return;
        btnRobotAlbum.Enabled = !_closing && !_albumOpening &&
            _tutkStreamAvailable && _tutkPlayer?.SupportsSeMedia == true;
    }

    private void btnSnapshot_Click(object? sender, EventArgs e)
    {
        if (!btnSnapshot.Enabled || _captureBusy) return;
        _captureActionTask = CapturePhotoOnBothSidesAsync();
    }

    private async Task CapturePhotoOnBothSidesAsync()
    {
        _captureBusy = true;
        UpdateCaptureButtons();
        var operationId = _seCaptureCoordinator.CreateOperationId();
        var operationCreatedAtUtc = DateTimeOffset.UtcNow;
        var deviceTask = _seCaptureCoordinator.TakePhotoAsync(
            operationId, operationCreatedAtUtc);
        string? localPath = null;
        string? localError = null;
        var imageSize = Size.Empty;
        try
        {
            using var bitmap = await _videoPipeline.CaptureNextSourceBitmapAsync();
            imageSize = bitmap.Size;
            localPath = SourceVideoCapture.NewPath("png");
            var path = localPath;
            _snapshotTask = Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            });
            await _snapshotTask;
            using var verification = System.Drawing.Image.FromFile(path);
            if (verification.Width != bitmap.Width || verification.Height != bitmap.Height)
                throw new InvalidDataException("Local PNG dimensions invalid.");
        }
        catch (Exception exception)
        {
            localError = FormatException(exception);
            if (localPath is not null)
            {
                try { if (File.Exists(localPath)) File.Delete(localPath); }
                catch { }
            }
        }

        AppendLog(localError is null
            ? $"Snapshot {operationId}: Local image verified ({imageSize.Width}×{imageSize.Height}): {localPath}"
            : $"Snapshot {operationId}: Local save failed: {localError}");

        try
        {
            LogSeCaptureResult(await deviceTask, "Robot snapshot");
        }
        catch (Exception exception)
        {
            AppendLog($"Snapshot {operationId}: Robot snapshot failed: {FormatException(exception)}");
        }
        finally
        {
            _captureBusy = false;
            UpdateCaptureButtons();
        }
    }

    private void btnRecord_Click(object? sender, EventArgs e)
    {
        if (!btnRecord.Enabled || _captureBusy) return;
        _captureActionTask = ToggleRecordingOnBothSidesAsync();
    }

    private async Task ToggleRecordingOnBothSidesAsync()
    {
        _captureBusy = true;
        UpdateCaptureButtons();
        try
        {
            var state = _seCaptureCoordinator.RecordingState;
            var remoteStopPending = state == SeDeviceRecordingState.StopPendingConfirmation;
            var shouldStop = _capture.IsRecording || _seCaptureCoordinator.CanRequestStop;
            if (shouldStop)
            {
                // Initiate local finalization and device stop before awaiting
                // either side, so a slow file flush cannot delay the command.
                var localStopTask = _capture.IsRecording
                    ? _capture.StopRecordingAsync()
                    : null;
                var deviceStopTask = _seCaptureCoordinator.CanRequestStop
                    ? _seCaptureCoordinator.StopRecordingAsync(allowUnknown: state == SeDeviceRecordingState.Unknown)
                    : null;

                if (localStopTask is not null)
                {
                    try { await localStopTask; }
                    catch (Exception exception)
                    {
                        AppendLog("Could not stop local recording: " + FormatException(exception));
                    }
                }
                if (deviceStopTask is not null)
                {
                    try { LogSeCaptureResult(await deviceStopTask, "Stop robot recording"); }
                    catch (Exception exception)
                    {
                        AppendLog("Could not stop robot recording: " + FormatException(exception));
                    }
                }
                else if (remoteStopPending)
                    AppendLog("Stop already sent. Check the robot for the saved file.");
            }
            else
            {
                if (remoteStopPending)
                    AppendLog("Previous recording stop/save unconfirmed. Starting a new recording.");

                var operationId = _seCaptureCoordinator.CreateOperationId();
                var operationCreatedAtUtc = DateTimeOffset.UtcNow;
                var deviceStartTask = _seCaptureCoordinator.StartRecordingAsync(
                    operationId, operationCreatedAtUtc);
                string? localPath = null;
                string? localError = null;
                try
                {
                    var size = _videoPipeline.SourceFrameSize;
                    _capture.SetVideoDimensions(size.Width, size.Height);
                    localPath = _capture.StartRecording(operationId);
                    _localRecordingOperationId = operationId;
                }
                catch (Exception exception)
                {
                    localError = FormatException(exception);
                }

                AppendLog(localError is null
                    ? $"Recording {operationId}: Local recording started. Waiting for a keyframe: {localPath}"
                    : $"Recording {operationId}: Local recording failed: {localError}");
                LogSeCaptureResult(await deviceStartTask, "Start robot recording");
            }
        }
        catch (Exception exception) { AppendLog("Recording failed: " + FormatException(exception)); }
        finally { _captureBusy = false; UpdateCaptureButtons(); }
    }

    private void LogSeCaptureResult(SeCaptureCommandResult result, string label)
    {
        var ioCtrlType = result.Command switch
        {
            SeCaptureDeviceCommand.TakePhoto => 39169,
            SeCaptureDeviceCommand.StartRecording => 39170,
            SeCaptureDeviceCommand.StopRecording => 39171,
            _ => 0
        };
        var robot = result.RobotId > 0
            ? SensitiveDataMasker.MaskRobotId(result.RobotId)
            : "unknown";
        var prefix = $"{label} (Operation {result.OperationId}, Robot {robot}, " +
                     $"session {result.SessionGeneration}, IOCTRL {ioCtrlType}): ";
        if (result.Submitted)
        {
            var commandStatus = result.Command == SeCaptureDeviceCommand.StopRecording
                ? "Stop request accepted by TUTK"
                : "Request accepted by TUTK";
            AppendLog(prefix + commandStatus + ". Check the robot for the resulting file.");
        }
        else if (result.NativeResult is int nativeResult)
        {
            AppendLog(prefix + $"SDK rejected request with code {nativeResult}. No device confirmation.");
        }
        else
        {
            AppendLog(prefix + $"Not sent: {result.Error ?? "Unknown error"}. No device confirmation.");
        }
    }

    private void Capture_RecordingEnded(CaptureResult result)
    {
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (_localRecordingOperationId == result.OperationId)
                    _localRecordingOperationId = null;
                UpdateCaptureButtons();
                var operation = string.IsNullOrWhiteSpace(result.OperationId)
                    ? string.Empty
                    : $"Operation {result.OperationId}: ";
                AppendLog(result.Error is null
                    ? $"{operation}Recording saved ({result.Frames} frames, audio {result.AudioSamples} samples): {result.Path}"
                    : $"{operation}Recording ended ( {result.Frames} frames): {result.Path}. {result.Error.Message}");
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void PollVideoDiagnostics()
    {
        if (Interlocked.CompareExchange(ref _diagnosticPollPending, 1, 0) != 0)
            return;

        try
        {
            if (IsDisposed || _tutkPlayer is null)
                return;

            var player = _tutkPlayer;
            _nativeVideoDiagnostics = _videoPipeline.GetDiagnosticsSnapshot();
            var playback = videoView.SamplePlayback();
            _paintedFps = playback.Fps;
            var nativeStats = _nativeVideoDiagnostics;
            _tutkNative?.WriteDiagnostic("native_video_stats", new Dictionary<string, object?>
            {
                ["sessionGeneration"] = player.SessionGeneration,
                ["codecId"] = nativeStats.CodecId,
                ["decodedFps"] = nativeStats.DecodedFps,
                ["presentedFps"] = nativeStats.PresentedFps,
                ["paintedFps"] = playback.Fps,
                ["skippedPaints"] = playback.Skipped,
                ["encodedQueueDepth"] = nativeStats.EncodedQueueDepth,
                ["encodedQueueBytes"] = nativeStats.EncodedQueueBytes,
                ["encodedQueueMaxAgeMs"] = nativeStats.EncodedQueueMaxAgeMs,
                ["decodedQueueDepth"] = nativeStats.DecodedQueueDepth,
                ["decodedQueueDurationMs"] = nativeStats.DecodedQueueDurationMs,
                ["presentationLatencyMs"] = nativeStats.PresentationLatencyMs,
                ["frameNumberGaps"] = nativeStats.FrameNumberGaps,
                ["decoderErrors"] = nativeStats.DecoderErrors,
                ["decoderResets"] = nativeStats.DecoderResets,
                ["droppedEncodedFrames"] = nativeStats.DroppedEncodedFrames,
                ["droppedDecodedFrames"] = nativeStats.DroppedDecodedFrames,
                ["decodedQueueOverflowDrops"] = nativeStats.DecodedQueueOverflowDrops,
                ["dueFrameCoalescedDrops"] = nativeStats.DueFrameCoalescedDrops,
                ["recoveryFrameDrops"] = nativeStats.RecoveryFrameDrops,
                ["schedulerRecoveries"] = nativeStats.SchedulerRecoveries,
                ["schedulerState"] = nativeStats.SchedulerState,
                ["schedulerTickP50Ms"] = nativeStats.SchedulerTickP50Ms,
                ["schedulerTickP95Ms"] = nativeStats.SchedulerTickP95Ms,
                ["targetPts100ns"] = nativeStats.TargetPts100ns,
                ["oldestPts100ns"] = nativeStats.OldestPts100ns,
                ["newestPts100ns"] = nativeStats.NewestPts100ns,
                ["schedulerPhaseErrorMs"] = nativeStats.SchedulerPhaseErrorMs,
                ["schedulerBufferSpanMs"] = nativeStats.SchedulerBufferSpanMs,
                ["msSinceLastHandoff"] = nativeStats.MsSinceLastHandoff,
                ["lastSchedulerRecoveryReason"] = nativeStats.LastSchedulerRecoveryReason,
                ["lastSchedulerRecoveryMagnitudeMs"] = nativeStats.LastSchedulerRecoveryMagnitudeMs,
                ["ptsSource"] = nativeStats.PtsSource,
                ["decodeP50Ms"] = nativeStats.DecodeP50Ms,
                ["decodeP95Ms"] = nativeStats.DecodeP95Ms,
                ["conversionP50Ms"] = nativeStats.ConversionP50Ms,
                ["conversionP95Ms"] = nativeStats.ConversionP95Ms,
                ["presentP50Ms"] = nativeStats.PresentP50Ms,
                ["presentP95Ms"] = nativeStats.PresentP95Ms,
                ["allocatedBytes"] = nativeStats.AllocatedBytes,
                ["gcCollections"] = nativeStats.GcCollections,
                ["decoderBackend"] = nativeStats.DecoderBackend,
                ["rendererBackend"] = nativeStats.RendererBackend
            });
            UpdateConnectionDiagnostics();
        }
        catch
        {
            // Diagnostics must never interrupt video playback.
        }
        finally
        {
            Interlocked.Exchange(ref _diagnosticPollPending, 0);
        }
    }

    private void ResetConnectionDiagnostics(string status)
    {
        _tutkSessionInfo = null;
        _tutkReceiveStats = null;
        _nativeVideoDiagnostics = null;
        _paintedFps = 0;
        _videoDiagnosticStatus = status;
        UpdateConnectionDiagnostics();
    }

    private void UpdateConnectionDiagnostics()
    {
        if (lblConnectionDiagnostics is null || lblConnectionDiagnostics.IsDisposed)
            return;

        var info = _tutkSessionInfo;
        var connection = info is null
            ? _videoDiagnosticStatus
            : $"{_videoDiagnosticStatus} / {info.ConnectionType}";

        var secure = info?.Secure == true ? "yes" : "no";
        var nativeStats = _nativeVideoDiagnostics;
        var codec = nativeStats?.CodecId switch
        {
            78 => "H.264",
            80 => "H.265",
            int value => $"ID={value}",
            _ => "waiting"
        };
        var receive = _tutkReceiveStats is null
            ? "--"
            : $"{_tutkReceiveStats.ReceiveMbps:0.00}Mbps/{_tutkReceiveStats.ReceiveFps:0.0}fps" +
              $" drop={_tutkReceiveStats.DroppedFrames}";
        lblConnectionDiagnostics.Text =
            $"Status: {connection}\r\n" +
            $"Video: {codec}   Secure: {secure}\r\n" +
            $"Received: {receive}\r\n" +
            $"Playback: {_paintedFps:0.0} fps";
    }

    private void SetBusy(bool busy)
    {
        _uiBusy = busy;
        if (busy)
            ResetMovementControl(disarmKeyboard: true, sendStop: true, reason: "ui_busy");
        btnLogin.Enabled = !busy;
        btnSettings.Enabled = !busy;
        btnConnect.Enabled = !busy && _loggedIn && cmbRobots.Visible &&
                             cmbRobots.Items.OfType<EnabotRobot>().Any();
        txtAccount.Enabled = !busy;
        txtPassword.Enabled = !busy;
        cmbRegion.Enabled = !busy;
        cmbRobots.Enabled = !busy && _loggedIn && cmbRobots.Visible && cmbRobots.Items.Count > 0;
        UpdateMovementControls();
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
    }

    private async void btnSettings_Click(object? sender, EventArgs e)
    {
        if (btnSettings.Enabled == false) return;

        using var dialog = new AppSettingsForm(_settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        await ApplySettingsAsync(dialog.Settings);
    }

    private async void AccountRegionChanged(object? sender, EventArgs e)
    {
        if (cmbRegion.SelectedItem is not AccountRegion region || region.Code == _settings.LoginRegion)
            return;

        var next = _settings.Clone();
        next.SwitchRegion(region);
        txtPassword.Clear();
        await ApplySettingsAsync(next);
        cmbRegion.SelectedItem = AccountRegion.Resolve(_settings.LoginRegion);
    }

    private async Task ApplySettingsAsync(AppSettings next)
    {
        SetBusy(true);
        try
        {
            await StopTutkAsync();
            next.Save();
            _settings = next;
            _settings.ApplyEnvironmentOverrides();
            _settings.Normalize();
            _videoPipeline.Configure(_settings);

            cmbRobots.Items.Clear();
            _tutkNative?.Dispose();
            _tutkNative = null;
            _apiClient?.Dispose();
            _apiClient = null;
            _loggedIn = false;
            btnConnect.Enabled = false;
            SetStatus("Signed out");
            LoadTutkSdkAtStartup();
            AppendLog("Settings saved. TUTK SDK reloaded. Sign in again. ");
        }
        catch (Exception exception)
        {
            AppendLog("Could not save settings: " + FormatException(exception));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetStatus(string status) => lblStatus.Text = status;

    private void AppendLog(string message)
    {
        if (txtLog.IsDisposed) return;
        message = MaskSensitiveLogValues(message);
        if (txtLog.TextLength > 64000) txtLog.Clear();
        txtLog.AppendText($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {message}{Environment.NewLine}");
    }

    private string MaskSensitiveLogValues(string message)
    {
        message = SensitiveDataMasker.RedactKnownValue(
            message, txtAccount.Text, SensitiveDataMasker.MaskAccount(txtAccount.Text), ignoreCase: true);
        message = SensitiveDataMasker.RedactKnownValue(message, txtPassword.Text, "[redacted]");
        message = SensitiveDataMasker.RedactKnownValue(message, _settings?.BodyEncryptKeyS2, "[redacted]");
        message = SensitiveDataMasker.RedactKnownValue(message, _settings?.AccessKeySecretS2, "[redacted]");
        message = SensitiveDataMasker.RedactKnownValue(message, _settings?.TutkLicense, "[redacted]");
        message = SensitiveDataMasker.RedactKnownValue(message, _settings?.TutkAuthKey, "[redacted]");
        message = SensitiveDataMasker.RedactKnownValue(
            message, _apiClient?.UserId, SensitiveDataMasker.MaskIdentifier(_apiClient?.UserId));
        if (cmbRobots.Items.Count == 0)
            return message;

        foreach (var robot in cmbRobots.Items.OfType<EnabotRobot>())
        {
            message = SensitiveDataMasker.RedactKnownValue(
                message,
                robot.RobotId.ToString(CultureInfo.InvariantCulture),
                SensitiveDataMasker.MaskRobotId(robot.RobotId));
            message = SensitiveDataMasker.RedactKnownValue(
                message, robot.Account, SensitiveDataMasker.MaskAccount(robot.Account), ignoreCase: true);
            message = SensitiveDataMasker.RedactKnownValue(message, robot.Password, "[redacted]");
            message = SensitiveDataMasker.RedactKnownValue(message, robot.Udid, "[redacted]");
            message = SensitiveDataMasker.RedactKnownValue(message, robot.Tkid, "[redacted]");
        }

        return message;
    }

    private static string FormatException(Exception exception)
    {
        if (exception is AggregateException aggregate)
            exception = aggregate.GetBaseException();
        return exception.Message;
    }

    private async void Form1_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_closing) { e.Cancel = !_closeReady; return; }
        e.Cancel = true;
        AppendLog("Closing video and TUTK session…");
        ResetMovementControl(disarmKeyboard: true, sendStop: false, reason: "form_close");
        _closing = true;
        Application.RemoveMessageFilter(_movementKeyFilter);
        UpdateCaptureButtons();
        _diagnosticTimer.Stop();
        _diagnosticTimer.Dispose();
        _movementTimer.Stop();
        _movementTimer.Dispose();
        try
        {
            await StopTutkAsync();
            if (_snapshotTask is not null) await _snapshotTask;
        }
        catch (Exception exception)
        {
            AppendLog("Could not close stream: " + FormatException(exception));
        }

        try
        {
            try { if (_snapshotTask is not null) await _snapshotTask; }
            catch (Exception ex) { AppendLog("Snapshot failed: " + FormatException(ex)); }
            _audioPlayback.Dispose();
            _videoPipeline.Dispose();
            _tutkNative?.Dispose();
            _tutkNative = null;
            _apiClient?.Dispose();
        }
        catch (Exception ex) { AppendLog("Cleanup failed: " + FormatException(ex)); }
        finally { _closeReady = true; Close(); }
    }
}

