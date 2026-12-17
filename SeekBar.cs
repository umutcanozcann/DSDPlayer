using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DSDPlayer;

// Tıklanıp sürüklenebilen ilerleme çubuğu. Bırakınca Seeked olayı (0..1) gelir.
sealed class SeekBar : Control
{
    double _value;
    bool _hover;

    public bool Dragging { get; private set; }
    public event Action<double>? Seeked;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TrackColor { get; set; } = Color.FromArgb(58, 63, 75);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Color.FromArgb(94, 196, 160);

    public SeekBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Cursor = Cursors.Hand;
        Height = 22;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => _value;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
            if (Math.Abs(v - _value) < 0.0005) return;
            _value = v;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int h = Math.Max(4, Height / 5);
        int r = Math.Max(5, Height / 3);
        var track = new RectangleF(r, (Height - h) / 2f, Math.Max(1, Width - 2 * r), h);
        using (var b = new SolidBrush(TrackColor)) Fill(g, b, track);
        if (!Enabled) return;
        var fill = track with { Width = (float)(track.Width * _value) };
        using (var b = new SolidBrush(FillColor)) if (fill.Width > 0) Fill(g, b, fill);
        if (_hover || Dragging)
        {
            float x = track.X + fill.Width;
            using var kb = new SolidBrush(Color.White);
            g.FillEllipse(kb, x - r, Height / 2f - r, 2 * r, 2 * r);
        }
    }

    static void Fill(Graphics g, Brush b, RectangleF rc)
    {
        float d = rc.Height;
        using var p = new GraphicsPath();
        if (rc.Width <= d) { g.FillEllipse(b, rc.X, rc.Y, Math.Max(rc.Width, 1), d); return; }
        p.AddArc(rc.X, rc.Y, d, d, 90, 180);
        p.AddArc(rc.Right - d, rc.Y, d, d, 270, 180);
        p.CloseFigure();
        g.FillPath(b, p);
    }

    double FromX(int x)
    {
        int r = Math.Max(5, Height / 3);
        return Math.Clamp((x - r) / (double)Math.Max(1, Width - 2 * r), 0, 1);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!Enabled || e.Button != MouseButtons.Left) return;
        Dragging = true;
        Capture = true;
        Value = FromX(e.X);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Dragging) Value = FromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!Dragging) return;
        Dragging = false;
        Capture = false;
        Value = FromX(e.X);
        Invalidate();
        Seeked?.Invoke(_value);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
}
