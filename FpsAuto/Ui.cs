using System.Drawing.Drawing2D;

// The look shared by every control of the window. Same style as RamAuto.
static class Ui
{
    public static readonly Color Back = Color.FromArgb(16, 16, 20), Card = Color.FromArgb(27, 27, 33), Raised = Color.FromArgb(48, 48, 57),
        Soft = Color.FromArgb(158, 158, 170), Bright = Color.FromArgb(240, 240, 244), Accent = Color.FromArgb(96, 176, 255);
    public static float Scale = 1;
    public static int S(int v) => (int)Math.Round(v * Scale);
    public static Font F(float px, bool bold = false) => new(bold ? "Segoe UI Semibold" : "Segoe UI", px * Scale, FontStyle.Regular, GraphicsUnit.Pixel);

    public static void Fill(Graphics g, Color c, Rectangle r, int radius, bool outline = false)
    {
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        using var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(c);
        g.FillPath(brush, p);
        if (outline) using (var pen = new Pen(Color.White, S(2))) g.DrawPath(pen, p);
    }

    public static void Text(Graphics g, string text, Font font, Color c, Rectangle r, TextFormatFlags align = TextFormatFlags.Left) =>
        TextRenderer.DrawText(g, text, font, r, c, align | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
}

// These stay real check boxes, radio buttons and buttons, so keyboard and screen readers work; only the drawing changes.
sealed class Toggle : CheckBox
{
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        Ui.Text(g, Text, Font, Ui.Bright, new Rectangle(0, 0, Width - Ui.S(44), Height));
        var r = new Rectangle(Width - Ui.S(37), (Height - Ui.S(20)) / 2, Ui.S(36), Ui.S(20));
        Ui.Fill(g, Checked ? Ui.Accent : Ui.Raised, r, r.Height / 2, Focused && ShowFocusCues);
        int k = Ui.S(14), gap = (r.Height - k) / 2;
        using var knob = new SolidBrush(Checked ? Color.White : Ui.Soft);
        g.FillEllipse(knob, Checked ? r.Right - k - gap : r.Left + gap, r.Top + gap, k, k);
    }
}

sealed class Choice : RadioButton
{
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Ui.Raised);
        if (Checked) Ui.Fill(e.Graphics, Ui.Accent, new Rectangle(Ui.S(3), Ui.S(3), Width - Ui.S(6) - 1, Height - Ui.S(6) - 1), Ui.S(7), Focused && ShowFocusCues);
        Ui.Text(e.Graphics, Text, Font, Checked ? Ui.Back : Ui.Bright, ClientRectangle, TextFormatFlags.HorizontalCenter);
    }
}

sealed class BigButton : Button
{
    public BigButton() { FlatStyle = FlatStyle.Flat; }   // in dark mode Windows paints the standard one itself
    public bool Quiet;      // grey instead of blue
    bool hover;
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        bool blue = Enabled && !Quiet;
        var c = blue ? Ui.Accent : Ui.Raised;
        e.Graphics.Clear(BackColor);
        Ui.Fill(e.Graphics, hover && Enabled ? ControlPaint.Light(c, 0.25f) : c, new Rectangle(0, 0, Width - 1, Height - 1), Ui.S(10), Focused && ShowFocusCues);
        Ui.Text(e.Graphics, Text, Font, blue ? Ui.Back : Enabled ? Ui.Bright : Ui.Soft, ClientRectangle, TextFormatFlags.HorizontalCenter);
    }
}
