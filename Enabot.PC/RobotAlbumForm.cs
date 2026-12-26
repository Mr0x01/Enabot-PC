using System.Diagnostics;

namespace Enabot.PC;

internal sealed partial class RobotAlbumForm : Form
{
    private readonly EnabotRobot _robot;
    private readonly Func<CancellationToken, Task<SeMediaSession>> _sessionFactory;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _shutdownGate = new();
    private readonly Dictionary<string, string> _downloaded =
        new(StringComparer.OrdinalIgnoreCase);
    private SeMediaSession? _session;
    private CancellationTokenSource? _operationCancellation;
    private Task? _activeOperation;
    private Task? _shutdownTask;
    private SeMediaEntry[] _entries = [];
    private bool _busy;
    private bool _allowClose;
    private bool _shutdownStarted;

    public RobotAlbumForm(
        EnabotRobot robot,
        Func<CancellationToken, Task<SeMediaSession>> sessionFactory)
    {
        _robot = robot;
        _sessionFactory = sessionFactory;
        InitializeComponent();
        Text = $"Robot album - {robot}";
        _filter.SelectedIndex = _view.SelectedIndex = 0;
        _gallery.LargeImageList = _tiles;
        _gallery.SelectedIndexChanged += (_, _) => UpdateActionButtons();
        _gallery.DoubleClick += async (_, _) => await DownloadAndOpenSelectedAsync();
        _view.SelectedIndexChanged += (_, _) => RenderEntries();
        _previewTimer.Tick += (_, _) => UpdatePreviews();
        Disposed += (_, _) => { _previewTimer.Dispose(); _tiles.Dispose(); };
        Shown += async (_, _) => await RefreshAsync();
        FormClosing += AlbumForm_FormClosing;
        _filter.SelectedIndexChanged += (_, _) => RenderEntries();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _downloadOpen.Click += async (_, _) => await DownloadAndOpenSelectedAsync();
        _openLocal.Click += (_, _) => OpenLocalSelected();
        _delete.Click += async (_, _) => await DeleteSelectedAsync();
        _openFolder.Click += (_, _) => OpenDownloadFolder();
        _cancel.Click += (_, _) => _operationCancellation?.Cancel();
        _grid.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0)
                await DownloadAndOpenSelectedAsync();
        };
        _grid.SelectionChanged += (_, _) => UpdateActionButtons();
        UpdateActionButtons();
    }

    private async Task RefreshAsync()
    {
        await RunOperationAsync(async cancellationToken =>
        {
            SetStatus("Loading robot photos and videos…");
            var session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
            var entries = await session.ListAllAsync(cancellationToken).ConfigureAwait(false);
            PostUi(() =>
            {
                _entries = entries.ToArray();
                RenderEntries();
                SetStatus($"Loaded {_entries.Count(x => x.Kind == SeMediaKind.Photo)} photos, {_entries.Count(x => x.Kind == SeMediaKind.Video)} videos.");
            });
        });
    }

    private async Task DownloadAndOpenSelectedAsync()
    {
        var entry = SelectedEntry();
        if (entry is null)
        {
            SetStatus("Select a photo or video.");
            return;
        }

        await RunOperationAsync(async cancellationToken =>
        {
            var localPath = GetDownloadedPath(entry);
            if (localPath is null || !File.Exists(localPath))
            {
                SetStatus($"Downloading from robot: {entry.FileName}");
                _progress.Value = 0;
                var previousSession = _session;
                var session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
                var downloadEntry = entry;
                if (!ReferenceEquals(previousSession, session))
                {
                    var refreshed = await session.ListAllAsync(cancellationToken).ConfigureAwait(false);
                    PostUi(() =>
                    {
                        _entries = refreshed.ToArray();
                        RenderEntries();
                    });
                    downloadEntry = refreshed.FirstOrDefault(item => item == entry)
                        ?? throw new IOException("File changed. Select it again from the refreshed album.");
                }
                localPath = await session.DownloadAsync(
                    downloadEntry,
                    DownloadDirectory,
                    cancellationToken).ConfigureAwait(false);
                _downloaded[entry.DevicePath] = localPath;
            }

            PostUi(() =>
            {
                SetStatus("Download complete. Opening file…");
                OpenPath(localPath);
                RenderEntries();
            });
        });
    }

    private async Task DeleteSelectedAsync()
    {
        var entry = SelectedEntry();
        if (entry is null)
        {
            SetStatus("Select a file to delete.");
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Delete this file from the robot?\r\n\r\nRobot: {_robot}\r\nFile: {entry.FileName}\r\n\r\nDownloaded copies will be kept.",
            "Delete from robot",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes)
            return;

        await RunOperationAsync(async cancellationToken =>
        {
            SetStatus($"Deleting from robot: {entry.FileName}");
            var session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
            await session.DeleteAsync(entry, cancellationToken).ConfigureAwait(false);
            var refreshed = await session.ListAllAsync(cancellationToken).ConfigureAwait(false);
            var stillListed = refreshed.Any(x =>
                string.Equals(x.DevicePath, entry.DevicePath, StringComparison.OrdinalIgnoreCase));
            PostUi(() =>
            {
                _entries = refreshed.ToArray();
                RenderEntries();
                SetStatus(stillListed
                    ? "File still listed. Check the mobile App before retrying."
                    : $"Removed from robot: {entry.FileName}.Local copy kept.");
            });
        });
    }

    private void OpenLocalSelected()
    {
        var entry = SelectedEntry();
        var path = entry is null ? null : GetDownloadedPath(entry);
        if (path is null || !File.Exists(path))
        {
            SetStatus("Use Download & open first.");
            return;
        }
        OpenPath(path);
    }

    private void OpenDownloadFolder()
    {
        var directory = DownloadDirectory;
        Directory.CreateDirectory(directory);
        OpenPath(directory);
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action)
    {
        if (_busy || _shutdownStarted)
            return;
        _busy = true;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operationCancellation = cancellation;
        UpdateActionButtons();
        var task = ExecuteAsync();
        _activeOperation = task;
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Canceled.");
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message);
            MessageBox.Show(this, exception.Message, "Album operation failed",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _operationCancellation = null;
            _activeOperation = null;
            cancellation.Dispose();
            _busy = false;
            UpdateActionButtons();
        }

        async Task ExecuteAsync()
        {
            // Album commands share one device channel with thumbnail downloads.
            if (_previewTask is not null) await _previewTask;
            cancellation.Token.ThrowIfCancellationRequested();
            await action(cancellation.Token);
        }
    }

    private async Task<SeMediaSession> GetSessionAsync(CancellationToken cancellationToken)
    {
        if (_session is { IsUsable: true } current)
            return current;
        DetachSession();

        SetStatus("Connecting to TUTK channel 4 album…");
        // Subscribe on the UI thread so closing during native open cannot leave a stale listener.
        var session = await _sessionFactory(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _session = session;
        session.Info += Session_Info;
        session.Failed += Session_Failed;
        session.DownloadProgress += Session_DownloadProgress;
        return session;
    }

    private void DetachSession()
    {
        // Channel 4 belongs to the video session. Reopening it on the same SID
        // can succeed locally yet leave directory requests unanswered.
        if (_session is not { } session) return;
        _session = null;
        session.Info -= Session_Info;
        session.Failed -= Session_Failed;
        session.DownloadProgress -= Session_DownloadProgress;
    }

    private void Session_Info(string message) => PostUi(() => SetStatus(message));

    private void Session_Failed(Exception exception) =>
        PostUi(() => SetStatus("Album disconnected: " + exception.Message));

    private void Session_DownloadProgress(long received, long? total)
    {
        PostUi(() =>
        {
            if (_loadingPreview) return;
            if (total is > 0)
            {
                var value = (int)Math.Clamp(received * 1000d / total.Value, 0, 1000);
                _progress.Value = value;
                SetStatus($"Downloading: {received:N0} / {total.Value:N0} bytes");
            }
            else
            {
                _progress.Style = ProgressBarStyle.Marquee;
                SetStatus($"Downloading: {received:N0} bytes (size unknown)");
            }
        });
    }

    private void RenderEntries()
    {
        if (IsDisposed)
            return;
        var selected = SelectedEntry()?.DevicePath;
        _grid.Rows.Clear();
        ClearGallery();

        _gallery.Visible = _view.SelectedIndex == 1;
        _grid.Visible = !_gallery.Visible;
        var filterIndex = _filter.SelectedIndex;
        var visible = _entries.Where(entry =>
            filterIndex == 0 ||
            filterIndex == 1 && entry.Kind == SeMediaKind.Photo ||
            filterIndex == 2 && entry.Kind == SeMediaKind.Video).ToArray();
        if (_view.SelectedIndex == 1)
        {
            ShowGallery(visible, selected);
            QueuePreviews();
            UpdateActionButtons();
            return;
        }
        foreach (var entry in visible)
        {
            var index = _grid.Rows.Add(
                entry.KindLabel,
                entry.FileName,
                entry.SizeLabel,
                entry.CapturedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
                "Robot");
            _grid.Rows[index].Tag = entry;
            if (entry.DevicePath == selected)
                _grid.CurrentCell = _grid.Rows[index].Cells["name"];
            _grid.Rows[index].Cells["name"].ToolTipText = entry.DevicePath;
            if (GetDownloadedPath(entry) is { } path && File.Exists(path))
                _grid.Rows[index].DefaultCellStyle.ForeColor = Color.FromArgb(35, 100, 65);
        }
        UpdateActionButtons();
    }

    private SeMediaEntry? SelectedEntry() =>
        _view.SelectedIndex == 1
            ? _gallery.SelectedItems.Count == 0 ? null : _gallery.SelectedItems[0].Tag as SeMediaEntry
            : _grid.CurrentRow?.Tag as SeMediaEntry;

    private string? GetDownloadedPath(SeMediaEntry entry) =>
        _downloaded.TryGetValue(entry.DevicePath, out var path) ? path : null;

    private static string DownloadDirectory => Path.Combine(AppContext.BaseDirectory, "Download");

    private void UpdateActionButtons()
    {
        if (_refresh is null)
            return;
        var hasSelection = SelectedEntry() is not null;
        _folderLabel.Text = "Saved to: " + DownloadDirectory;
        _refresh.Enabled = !_busy && !_shutdownStarted;
        _downloadOpen.Enabled = !_busy && !_shutdownStarted && hasSelection;
        _openLocal.Enabled = !_busy && !_shutdownStarted && hasSelection &&
            SelectedEntry() is { } entry &&
            GetDownloadedPath(entry) is { } localPath && File.Exists(localPath);
        _delete.Enabled = !_busy && !_shutdownStarted && hasSelection;
        _openFolder.Enabled = !_shutdownStarted;
        _cancel.Enabled = _busy && !_shutdownStarted;
        _progress.Style = ProgressBarStyle.Continuous;
    }

    private void SetStatus(string text)
    {
        if (!IsDisposed)
        {
            if (_status.InvokeRequired)
                PostUi(() => _status.Text = text);
            else
                _status.Text = text;
        }
    }

    private void PostUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            if (InvokeRequired)
                BeginInvoke(action);
            else
                action();
        }
        catch (InvalidOperationException) { }
    }

    private static void OpenPath(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void AlbumForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_allowClose)
            return;
        e.Cancel = true;
        _ = ShutdownAsync();
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownGate)
        {
            _shutdownTask ??= ShutdownCoreAsync();
            return _shutdownTask;
        }
    }

    private async Task ShutdownCoreAsync()
    {
        _shutdownStarted = true;
        _previewTimer.Stop();
        _lifetime.Cancel();
        _operationCancellation?.Cancel();
        UpdateActionButtons();
        // Return from FormClosing before calling Close again, even when idle.
        await Task.Yield();

        var active = _activeOperation ?? _previewTask;
        if (active is not null)
        {
            // Let a cancelled download reset the device before another window uses it.
            try { await active.WaitAsync(TimeSpan.FromSeconds(6)); }
            catch { }
        }

        DetachSession();
        _lifetime.Dispose();

        PostUi(() =>
        {
            _allowClose = true;
            Close();
        });
    }
}

