using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;

namespace Enabot.PC;

internal sealed partial class RobotAlbumForm
{
    private readonly System.Windows.Forms.Timer _previewTimer = new() { Interval = 60 };
    private bool _loadingPreview;
    private Task? _previewTask;
    private readonly ImageList _tiles = new()
    {
        ImageSize = new Size(192, 108),
        ColorDepth = ColorDepth.Depth32Bit
    };

    private void ClearGallery()
    {
        _previewTimer.Stop();
        _pendingPreviews.Clear();
        _paths.Clear();
        _failed.Clear();
        _visible.Clear();
        _loaded.Clear();
        _gallery.Items.Clear();
        _tiles.Images.Clear();
    }

    private void ShowGallery(SeMediaEntry[] files, string? selected)
    {
        _gallery.BeginUpdate();
        try
        {
            foreach (var file in files)
            {
                var item = _gallery.Items.Add(file.FileName);
                item.Tag = file;
                if (file.DevicePath == selected) item.Selected = true;
            }
            if (_gallery.SelectedItems.Count == 0 && files.Length > 0)
                _gallery.Items[0].Selected = true;
        }
        finally { _gallery.EndUpdate(); }
        if (_gallery.SelectedItems.Count > 0) _gallery.SelectedItems[0].EnsureVisible();
    }

    private readonly Dictionary<SeMediaEntry, string> _paths = new();
    private readonly HashSet<SeMediaEntry> _failed = new();
    private readonly List<ListViewItem> _visible = new();
    // Keep this list in ImageList slot order. Removing a slot shifts subsequent indices.
    private readonly List<ListViewItem> _loaded = new();
    private (Point Origin, Size Size)? _viewport;

    private void UpdatePreviews()
    {
        if (_shutdownStarted || _busy || !_gallery.Visible) return;
        var viewport = (_gallery.Items.Count == 0 ? Point.Empty : _gallery.Items[0].Bounds.Location, _gallery.ClientSize);
        if (_viewport != viewport)
        {
            _viewport = viewport;
            _visible.Clear();
            foreach (ListViewItem item in _gallery.Items)
                if (_gallery.ClientRectangle.IntersectsWith(item.Bounds)) _visible.Add(item);

            for (var i = _loaded.Count - 1; i >= 0; i--)
            {
                if (_visible.Contains(_loaded[i])) continue;
                _loaded[i].ImageIndex = -1;
                _loaded.RemoveAt(i);
                _tiles.Images.RemoveAt(i);
            }
            for (var i = 0; i < _loaded.Count; i++) _loaded[i].ImageIndex = i;
        }

        // Disk reads for visible tiles can proceed during a background transfer.
        SeMediaEntry? priority = null;
        foreach (var item in _visible)
        {
            if (item.ImageIndex >= 0 || item.Tag is not SeMediaEntry file ||
                PreviewSource(file) is not { } source || _failed.Contains(source)) continue;
            var path = _paths[source];
            if (!File.Exists(path))
            {
                priority ??= source;
                continue;
            }
            try
            {
                _ = _tiles.Handle;
                using var tile = ReadTile(path);
                _tiles.Images.Add(tile);
                item.ImageIndex = _loaded.Count;
                _loaded.Add(item);
            }
            catch (Exception ex)
            {
                _failed.Add(source);
                SetStatus($"Preview unavailable: {ex.Message}");
            }
        }

        if (_loadingPreview) return;
        // Prefetch off-screen entries to disk only, one transfer at a time.
        while (priority is null && _pendingPreviews.TryDequeue(out var next))
        {
            if (!_failed.Contains(next) && !File.Exists(_paths[next])) priority = next;
        }
        if (priority is null) return;
        _previewTask = GeneratePreviewAsync(priority, _paths[priority], _lifetime.Token);
    }

    private readonly Queue<SeMediaEntry> _pendingPreviews = new();
    private static SeMediaEntry? PreviewSource(SeMediaEntry entry) =>
        entry.Kind == SeMediaKind.Photo ? entry : entry.VideoPreview;

    private string CachePath(SeMediaEntry source)
    {
        var key = $"{_robot.RobotId}|{source.DevicePath}|{source.RawEntry}";
        return Path.Combine(AppContext.BaseDirectory, "Cache", "Images",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".jpg");
    }

    private void QueuePreviews()
    {
        _pendingPreviews.Clear();
        _viewport = null;
        foreach (var file in _entries)
        {
            if (PreviewSource(file) is not { } source) continue;
            var path = CachePath(source);
            if (_paths.TryAdd(source, path)) _pendingPreviews.Enqueue(source);
        }
        if (!_shutdownStarted) _previewTimer.Start();
    }

    private async Task GeneratePreviewAsync(SeMediaEntry source, string path, CancellationToken token)
    {
        _loadingPreview = true;
        try
        {
            var session = _session;
            var local = GetDownloadedPath(source);
            await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                var root = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(root);
                var temp = Path.Combine(root, Guid.NewGuid().ToString("N"));
                string? downloaded = null;
                try
                {
                    var input = local;
                    if (!File.Exists(input))
                    {
                        if (session is not { IsUsable: true }) throw new IOException("Album unavailable. Refresh to reconnect.");
                        input = downloaded = await session.DownloadAsync(source, temp, token);
                    }
                    token.ThrowIfCancellationRequested();
                    using var original = Image.FromFile(input);
                    var size = SeMediaProtocol.PreviewSize(original.Width, original.Height);
                    using var scaled = ResizePreview(original, size.Width, size.Height);
                    scaled.Save(temp + ".tmp", ImageFormat.Jpeg);
                    File.Move(temp + ".tmp", path, true);
                }
                finally
                {
                    File.Delete(temp + ".tmp");
                    if (downloaded is not null) File.Delete(downloaded);
                    if (Directory.Exists(temp)) Directory.Delete(temp);
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_shutdownStarted) return;
            _failed.Add(source);
            SetStatus($"Preview failed: {source.FileName} · {ex.Message}");
        }
        finally { _loadingPreview = false; }
    }

    private static Bitmap ReadTile(string path)
    {
        using var image = Image.FromFile(path);
        var ratio = Math.Min(192d / image.Width, 108d / image.Height);
        var width = Math.Max(1, (int)(image.Width * ratio));
        var height = Math.Max(1, (int)(image.Height * ratio));
        var tile = new Bitmap(192, 108);
        using var graphics = Graphics.FromImage(tile);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(image, (192 - width) / 2, (108 - height) / 2, width, height);
        return tile;
    }

    private static Bitmap ResizePreview(Image source, int width, int height)
    {
        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(result);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(source, 0, 0, width, height);
        return result;
    }
}

