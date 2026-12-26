using System.Drawing.Drawing2D;

namespace Enabot.PC;

public sealed class VirtualJoystick : Control
{
    private PointF _position;

    public bool IsDragging { get; private set; }
    public event Action<float, float>? AxesChanged;

    public VirtualJoystick()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        BackColor = Color.FromArgb(20, 25, 32);
        ForeColor = Color.FromArgb(225, 231, 239);
        AccessibleName = "Joystick";
        AccessibleDescription = "Drag to move or turn. Release to stop.";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var (center, radius) = Geometry();
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var well = new SolidBrush(Color.FromArgb(31, 41, 53));
        using var outline = new Pen(Color.FromArgb(113, 130, 150), 1.5f);
        using var guides = new Pen(Color.FromArgb(63, 77, 93));
        using var thumb = new SolidBrush(IsDragging ? Color.FromArgb(106, 210, 242) : Color.FromArgb(172, 188, 205));
        graphics.FillEllipse(well, Circle(center, radius));
        graphics.DrawEllipse(outline, Circle(center, radius));
        graphics.DrawLine(guides, center.X - radius, center.Y, center.X + radius, center.Y);
        graphics.DrawLine(guides, center.X, center.Y - radius, center.X, center.Y + radius);
        var travel = radius * 0.68f;
        var thumbCenter = new PointF(center.X + _position.X * travel, center.Y + _position.Y * travel);
        graphics.FillEllipse(thumb, Circle(thumbCenter, radius * 0.24f));
        TextRenderer.DrawText(graphics, "Joystick", Font,
            new Rectangle(0, (int)(center.Y + radius + 8), Width, Font.Height + 4),
            ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || IsDragging) return;
        var (center, radius) = Geometry();
        var dx = e.X - center.X;
        var dy = e.Y - center.Y;
        if (dx * dx + dy * dy > radius * radius) return;
        Capture = true;
        if (!Capture) return;
        IsDragging = true;
        UpdateAxes(e.Location, force: true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsDragging) return;
        if ((e.Button & MouseButtons.Left) == 0) Release();
        else UpdateAxes(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Release();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) Release();
    }

    public void CancelDrag()
    {
        if (!IsDragging) return;
        IsDragging = false;
        _position = PointF.Empty;
        Capture = false;
        Invalidate();
    }

    private void Release()
    {
        if (!IsDragging) return;
        CancelDrag();
        AxesChanged?.Invoke(0f, 0f);
    }

    private void UpdateAxes(Point location, bool force = false)
    {
        var (center, radius) = Geometry();
        var travel = radius * 0.68f;
        var (x, y) = TutkMovementProtocol.NormalizeJoystick((location.X - center.X) / travel,
            (location.Y - center.Y) / travel);
        var next = new PointF(x, y);
        if (!force && next == _position) return;
        _position = next;
        Invalidate();
        AxesChanged?.Invoke(x, y);
    }

    private (PointF Center, float Radius) Geometry() =>
        (new PointF(Width / 2f, (Height - Font.Height - 12) / 2f),
            Math.Max(1f, Math.Min(Width - 26, Height - Font.Height - 36) / 2f));

    private static RectangleF Circle(PointF center, float radius) =>
        new(center.X - radius, center.Y - radius, radius * 2, radius * 2);
}
