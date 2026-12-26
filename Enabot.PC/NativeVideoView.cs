using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Enabot.PC;

/// <summary>Displays pooled top-down BGRA frames without copying them into a second image.</summary>
public sealed class NativeVideoView : Control
{
    private readonly object _gate = new();
    private int? _session;
    private nint _window;
    private DecodedVideoFrame? _pending;
    private DecodedVideoFrame? _displayed;
    private long _sampleStart;
    private int _painted;
    private int _skipped;

    public NativeVideoView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Opaque, true);
        BackColor = Color.Black;
        TabStop = false;
        AccessibleName = "Live video";
    }

    // InvalidateRect schedules WM_PAINT without blocking the video scheduler.
    // Windows combines pending paint requests even when the window is minimized.
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool InvalidateRect(nint window, nint rect, bool erase);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        lock (_gate) _window = Handle;
        Invalidate();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        lock (_gate) _window = 0;
        base.OnHandleDestroyed(e);
    }

    // Only the UI thread changes sessions, paints or releases the displayed frame.
    internal void SetSession(int? generation)
    {
        lock (_gate)
        {
            _session = generation;
            _pending?.Dispose();
            _pending = null;
            _skipped = 0;
        }
        _displayed?.Dispose();
        _displayed = null;
        _painted = 0;
        _sampleStart = Stopwatch.GetTimestamp();
        if (IsHandleCreated) Invalidate();
    }

    // A true return transfers ownership from TutkVideoPipeline to this control.
    internal bool TrySubmitFrame(DecodedVideoFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < frame.Width * 4L ||
            frame.Stride % 4 != 0 || (long)frame.Stride * frame.Height > frame.Buffer.Length)
            return false;

        lock (_gate)
        {
            if (_session != frame.SessionGeneration) return false;
            if (_pending is not null)
            {
                _pending.Dispose();
                _skipped++;
            }
            _pending = frame;
            if (_window != 0) InvalidateRect(_window, 0, false);
            return true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var area = ClientSize;
        if (area.Width <= 0 || area.Height <= 0) return;

        bool fresh;
        lock (_gate)
        {
            fresh = _pending is not null;
            if (fresh)
            {
                _displayed?.Dispose();
                _displayed = _pending;
                _pending = null;
            }
        }

        if (_displayed is { } frame)
        {
            double scale = Math.Min((double)area.Width / frame.Width, (double)area.Height / frame.Height);
            int width = Math.Max(1, (int)Math.Round(frame.Width * scale));
            int height = Math.Max(1, (int)Math.Round(frame.Height * scale));
            var target = new Rectangle((area.Width - width) / 2, (area.Height - height) / 2, width, height);

            // GDI+ reads B,G,R,X in memory. Ignore alpha: camera video is opaque.
            // The bitmap is a temporary view; release it before unpinning the pool buffer.
            var pin = GCHandle.Alloc(frame.Buffer, GCHandleType.Pinned);
            try
            {
                using var bitmap = new Bitmap(frame.Width, frame.Height, frame.Stride,
                    PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(bitmap, target, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);
                if (fresh) _painted++;
            }
            finally { pin.Free(); }
        }
        base.OnPaint(e);
    }

    internal (double Fps, int Skipped) SamplePlayback()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(_sampleStart, now).TotalSeconds;
        var fps = seconds > 0 ? _painted / seconds : 0;
        _sampleStart = now;
        _painted = 0;
        lock (_gate)
        {
            var skipped = _skipped;
            _skipped = 0;
            return (fps, skipped);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) SetSession(null);
        base.Dispose(disposing);
    }
}

