using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;

// FPS of whatever window is in front, in its corner. Works with any window (OpenGL, Vulkan, DirectX...) because it counts
// the new pictures Windows receives from it. That also means it cannot count past what the monitor shows.
sealed class Counter : Form
{
    readonly ID3D11Device device;
    readonly Func<bool> paused;
    readonly System.Windows.Forms.Timer watch = new() { Interval = 100 };
    readonly Queue<double> times = new();        // when each picture of the last second was made, in ms
    readonly Font font = Ui.F(17, true);
    WindowCapture capture;
    IntPtr target;
    int refresh = 60;
    double drawnAt;
    string text = "";

    public Counter(Func<bool> paused)
    {
        this.paused = paused;
        device = Gpu.NewDevice(0, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0).Device;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false; Text = "FpsAuto contador";
        BackColor = Color.Black; DoubleBuffered = true; Size = new Size(Ui.S(94), Ui.S(30));
        SetLayeredWindowAttributes(Handle, 0, 190, 2);
        watch.Tick += (_, _) => Follow();
        watch.Start();
    }

    protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= Win.GlassStyle; return c; } }
    protected override bool ShowWithoutActivation => true;

    public static string Label(int fps, int refresh) => fps + (fps >= refresh - 2 ? "+" : "") + " FPS";

    // Pictures of the last second, oldest first. Measured between the first and the last one, as the newest are still on their way.
    public static int Rate(double[] at)
    {
        double span = at.Length < 2 ? 0 : at[^1] - at[0];
        return span < 500 ? at.Length : (int)Math.Round((at.Length - 1) * 1000 / span);
    }

    static double Now => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;   // same clock as the pictures

    void Follow()
    {
        var front = Win.GetForegroundWindow();
        if (paused() || !Win.IsApp(front) || !Win.ClientOnScreen(front, out var r)) { Drop(); return; }
        if (front != target)
        {
            Drop();
            target = front;
            refresh = Win.Refresh(Screen.FromHandle(front));
            try { capture = new WindowCapture(device, front, Count, new Windows.Graphics.SizeInt32 { Width = 16, Height = 16 }); }
            catch (Exception e) when (e is COMException or ArgumentException) { }   // some system windows cannot be captured: no counter there
            drawnAt = Now;
            return;
        }
        if (capture == null) return;
        if (Now - drawnAt >= 500)
        {
            drawnAt = Now;
            int fps;
            lock (times)
            {
                while (times.Count > 0 && times.Peek() < drawnAt - 1000) times.Dequeue();
                fps = Rate(times.ToArray());
            }
            text = Label(fps, refresh);
            Invalidate();
        }
        if (text != "") Win.SetWindowPos(Handle, -1, r.L + Ui.S(8), r.T + Ui.S(8), 0, 0, 0x51);   // topmost, keep size, show, never take the focus
    }

    void Count(WindowCapture c)
    {
        try { using var f = c.Next(); if (f != null) lock (times) times.Enqueue(f.SystemRelativeTime.TotalMilliseconds); }
        catch (Exception e) when (e is ObjectDisposedException or COMException) { }   // the last picture can arrive while closing
    }

    void Drop()
    {
        if (target == IntPtr.Zero) return;
        target = IntPtr.Zero; text = "";
        capture?.Dispose(); capture = null;
        lock (times) times.Clear();
        Win.ShowWindow(Handle, 0);
    }

    protected override void OnPaint(PaintEventArgs e) => Ui.Text(e.Graphics, text, font, Color.LightGreen, ClientRectangle, TextFormatFlags.HorizontalCenter);

    protected override void OnFormClosed(FormClosedEventArgs e) { watch.Stop(); Drop(); device.Dispose(); base.OnFormClosed(e); }

    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr w, uint key, byte alpha, uint flags);
}
