using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;

sealed class Options
{
    public volatile int Multiply = 2, Sharp = 5, GamePercent = 100;   // Sharp: 0 to 10
    public volatile bool ShowFps = true, Light, Counter;
}

// A click-through window over the whole monitor that shows the game bigger and with extra frames.
sealed class Scaler : Form
{
    readonly IntPtr game;
    readonly Options opt;
    readonly Rectangle screen;
    readonly int refresh;
    readonly Gpu gpu;
    readonly IDXGISwapChain1 chain;
    readonly ID3D11RenderTargetView back;
    readonly WindowCapture capture;
    readonly AutoResetEvent arrived = new(false);
    readonly System.Windows.Forms.Timer watch = new() { Interval = 50 };
    readonly Thread thread;
    readonly Placement before = new();
    readonly bool resized;
    volatile bool stop, showing;
    bool cursorHidden;
    public string Error;                 // why it stopped by itself, if it did
    public Exception Failure;            // the details, when it was a real error
    public volatile string Rate = "", Hint = "";     // Hint: something the user should know while it runs

    public Scaler(IntPtr game, Options opt)
    {
        this.game = game; this.opt = opt;
        var monitor = Screen.FromHandle(game);
        screen = monitor.Bounds;
        refresh = Win.Refresh(monitor);
        if (opt.GamePercent < 100) { GetWindowPlacement(game, before); resized = true; ShrinkGame(); }
        try
        {
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; Bounds = screen; ShowInTaskbar = false; Text = "FpsAuto";
            SetLayeredWindowAttributes(Handle, 0, 255, 2);
            gpu = new Gpu();
            using (var dxgi = gpu.Device.QueryInterface<IDXGIDevice1>())
            using (var adapter = dxgi.GetAdapter())
            using (var factory = adapter.GetParent<IDXGIFactory2>())
            {
                dxgi.MaximumFrameLatency = 1;
                chain = factory.CreateSwapChainForHwnd(gpu.Device, Handle, new SwapChainDescription1
                {
                    Width = (uint)screen.Width, Height = (uint)screen.Height, Format = Format.B8G8R8A8_UNorm, BufferCount = 3,
                    BufferUsage = Usage.RenderTargetOutput, SampleDescription = new SampleDescription(1, 0), SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch
                });
                factory.MakeWindowAssociation(Handle, WindowAssociationFlags.IgnoreAll);
            }
            using (var buffer = chain.GetBuffer<ID3D11Texture2D>(0)) back = gpu.Device.CreateRenderTargetView(buffer);

            capture = new WindowCapture(gpu.Device, game, _ => arrived.Set());
        }
        catch { Release(); throw; }
        MagInitialize();
        watch.Tick += (_, _) => Watch();
        watch.Start();
        thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        thread.Start();
        Watch();
    }

    protected override CreateParams CreateParams
    {
        get { var c = base.CreateParams; c.ExStyle |= Win.GlassStyle; return c; }
    }
    protected override bool ShowWithoutActivation => true;

    void ShrinkGame()
    {
        Win.ShowWindow(game, 9);   // leave maximized, or the size cannot change
        GetWindowRect(game, out var o); Win.GetClientRect(game, out var c);
        int w = screen.Width * opt.GamePercent / 100 + (o.R - o.L) - c.R, h = screen.Height * opt.GamePercent / 100 + (o.B - o.T) - c.B;
        Win.SetWindowPos(game, IntPtr.Zero, screen.X + (screen.Width - w) / 2, screen.Y + (screen.Height - h) / 2, w, h, 0x14);
    }

    // Covers the screen only while the game is in front, so Alt+Tab always works.
    void Watch()
    {
        if (!IsWindow(game)) { Finish("El juego se cerró"); return; }
        if (Error != null) { Finish(Error); return; }
        if (!Win.IsIconic(game) && Screen.FromHandle(game).Bounds != screen) { Finish("Cambió la pantalla: empieza otra vez"); return; }
        bool front = Win.GetForegroundWindow() == game && ClientOnScreen(out _);
        if (front != showing)
        {
            showing = front;
            if (front) { Win.ShowWindow(Handle, 4); Win.SetWindowPos(Handle, -1, screen.X, screen.Y, screen.Width, screen.Height, 0x10); }
            else Win.ShowWindow(Handle, 0);
            HideCursor(front);
        }
        // The real pointer stays inside the small game window; DrawPointer paints it in the scaled picture.
        if (front && ClientOnScreen(out var r)) ClipCursor(ref r);
    }

    void HideCursor(bool hide)
    {
        if (hide == cursorHidden) return;
        cursorHidden = hide;
        MagShowSystemCursor(!hide);
        if (!hide) ClipCursor(IntPtr.Zero);
    }

    void Finish(string why) { Error = why; watch.Stop(); BeginInvoke(Close); }

    bool ClientOnScreen(out Win.Rect r) => Win.ClientOnScreen(game, out r);

    void Loop()
    {
        timeBeginPeriod(1);
        try
        {
            var clock = Stopwatch.StartNew();
            double last = 0, gap = 0, hudAt = 0;
            int real = 0, shown = 0, late = 0, slow = 0, cap = 4, asked = opt.Multiply;
            bool light = opt.Light, any = false;   // any: at least one picture arrived
            bool ready = false;          // the previous frame can be used to make in-between ones
            void WaitUntil(double ms)
            {
                while (true)
                {
                    double left = ms - clock.Elapsed.TotalMilliseconds;
                    if (left <= 0) return;
                    if (left > 2) Thread.Sleep(1); else Thread.SpinWait(50);
                }
            }
            void Show(Gpu.Tex image)
            {
                float fit = Math.Min(screen.Width / (float)image.W, screen.Height / (float)image.H);
                DrawPointer(fit);
                gpu.Draw(image, back, screen.Width, screen.Height, Math.Min(screen.Width, (int)Math.Round(image.W * fit)), Math.Min(screen.Height, (int)Math.Round(image.H * fit)), opt.Sharp / 10f);
                chain.Present(0, PresentFlags.None).CheckError();
                shown++;
            }
            while (!stop)
            {
                arrived.WaitOne(100);
                double start = clock.Elapsed.TotalMilliseconds;
                if (start - hudAt >= 500)
                {
                    double s = (start - hudAt) / 1000;
                    Rate = $"{real / s:F0} → {shown / s:F0} FPS";
                    if (asked != opt.Multiply || light != opt.Light) { asked = opt.Multiply; light = opt.Light; cap = 4; slow = 0; }
                    // Frames piling up for a whole second: making extra ones takes longer than the game's own.
                    slow = start > 2000 && late * 4 > real ? slow + 1 : 0;
                    int now = Math.Min(asked, cap);
                    if (slow >= 2 && now > 1) { cap = now - 1; slow = 0; }
                    Hint = !any && start > 3000 ? "No llega imagen: pon el juego en modo ventana"
                        : cap < asked ? (cap == 1 ? "Sin generar" : $"Bajado a x{cap}") + ": la gráfica no da" + (opt.Light ? " para más" : ". Prueba Modo ligero") : "";
                    DrawHud();
                    hudAt = start; real = shown = late = 0;
                }
                Direct3D11CaptureFrame frame = null;
                for (var f = capture.Next(); f != null; f = capture.Next()) { if (frame != null) { frame.Dispose(); late++; } frame = f; real++; }
                if (frame == null) continue;
                any = true;
                using (frame)
                {
                    if (frame.ContentSize.Width != capture.Size.Width || frame.ContentSize.Height != capture.Size.Height) { capture.Resize(frame.ContentSize); ready = false; continue; }
                    double at = frame.SystemRelativeTime.TotalMilliseconds, d = at - last;
                    last = at;
                    if (d > 200) ready = false; else gap = gap == 0 ? d : gap * 0.9 + d * 0.1;
                    if (!showing || !TakeGame(frame)) { ready = false; continue; }
                }
                if (fresh) ready = false;
                int m = Math.Min(opt.Multiply, cap);
                if (m > 1) gpu.Analyze();
                bool canMake = ready;
                ready = m > 1;
                if (!canMake) m = 1;
                while (m > 1 && gap > 0 && 1000 / gap * (m - 1) >= refresh - 1) m--;   // more frames than the monitor can show are wasted work
                gpu.Light = opt.Light;
                for (int i = 1; i < m; i++)
                {
                    gpu.MakeMiddle(i / (float)m);
                    WaitUntil(start + (i - 1) * gap / m);
                    Show(gpu.Middle);
                }
                WaitUntil(start + (m - 1) * gap / m);
                Show(gpu.Current);
            }
        }
        catch (Exception e) { Failure = e; Error = Trouble.Explain(e); }
        finally { timeEndPeriod(1); }
    }

    bool fresh;

    // Copies the game's picture, without title bar or borders, into the pipeline.
    bool TakeGame(Direct3D11CaptureFrame frame)
    {
        if (!ClientOnScreen(out var c) || DwmGetWindowAttribute(game, 9, out var o, 16) != 0) return false;
        int x = Math.Max(0, c.L - o.L), y = Math.Max(0, c.T - o.T);
        int w = Math.Min(c.R - c.L, capture.Size.Width - x), h = Math.Min(c.B - c.T, capture.Size.Height - y);
        if (w < 64 || h < 64) return false;
        fresh = gpu.SetSource(w, h);
        gpu.NextFrame();
        using var tex = WindowCapture.Texture(frame);
        gpu.Ctx.CopySubresourceRegion(gpu.Current.T, 0, 0, 0, 0, tex, 0, new Vortice.Mathematics.Box(x, y, 0, x + w, y + h, 1));
        return true;
    }

    IntPtr pointerNow;
    Point hotspot;

    void DrawPointer(float fit)
    {
        var ci = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        var icon = GetCursorInfo(ref ci) && (ci.Flags & 1) != 0 ? ci.Cursor : IntPtr.Zero;   // zero when the game hides it
        if (icon != pointerNow)
        {
            pointerNow = icon;
            using var bmp = icon == IntPtr.Zero ? null : PointerPicture(icon);
            gpu.SetPointer(bmp);
        }
        if (icon != IntPtr.Zero && ClientOnScreen(out var r))
            gpu.PointerAt = new Point((int)((ci.At.X - r.L) * fit) - hotspot.X, (int)((ci.At.Y - r.T) * fit) - hotspot.Y);
    }

    // Drawn on black and on white: where the two differ, the pointer is see-through.
    Bitmap PointerPicture(IntPtr icon)
    {
        if (!GetIconInfo(icon, out var info)) return null;
        hotspot = new Point(info.X, info.Y);
        int w, h;
        using (var mask = Image.FromHbitmap(info.Mask)) { w = mask.Width; h = info.Color == IntPtr.Zero ? mask.Height / 2 : mask.Height; }
        DeleteObject(info.Mask); DeleteObject(info.Color);
        Bitmap On(Color back)
        {
            var b = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(b);
            g.Clear(back);
            var dc = g.GetHdc(); DrawIconEx(dc, 0, 0, icon, w, h, 0, IntPtr.Zero, 3); g.ReleaseHdc(dc);
            return b;
        }
        using Bitmap black = On(Color.Black), white = On(Color.White);
        var result = new Bitmap(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Color b = black.GetPixel(x, y), l = white.GetPixel(x, y);
                int a = Math.Clamp(255 - (l.G - b.G), 0, 255);   // "invert" pixels, as in the text pointer, come out solid white
                if (a > 0) result.SetPixel(x, y, Color.FromArgb(a, Math.Min(255, b.R * 255 / a), Math.Min(255, b.G * 255 / a), Math.Min(255, b.B * 255 / a)));
            }
        return result;
    }

    void DrawHud()
    {
        if (!opt.ShowFps) { gpu.SetHud(null); return; }
        using var bmp = new Bitmap(210, 38);
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.Clear(Color.FromArgb(150, 0, 0, 0));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.DrawString(Rate, font, Brushes.LightGreen, 8, 5);
        }
        gpu.SetHud(bmp);
    }

    void Release()
    {
        capture?.Dispose(); back?.Dispose(); chain?.Dispose(); gpu?.Dispose();
        if (resized && IsWindow(game)) SetWindowPlacement(game, before);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        watch.Stop();
        HideCursor(false);
        MagUninitialize();
        stop = true;
        arrived.Set();
        thread.Join();
        Release();
        base.OnFormClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)] class Placement { public int Length = 44, Flags, Show, MinX, MinY, MaxX, MaxY, L, T, R, B; }
    struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public Point At; }
    struct IconInfo { public int IsIcon, X, Y; public IntPtr Mask, Color; }
    [DllImport("user32")] static extern bool GetCursorInfo(ref CursorInfo c);
    [DllImport("user32")] static extern bool GetIconInfo(IntPtr icon, out IconInfo i);
    [DllImport("user32")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr w, int what, out Win.Rect r, int size);
    [DllImport("winmm")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm")] static extern uint timeEndPeriod(uint ms);
    [DllImport("magnification")] static extern bool MagInitialize();
    [DllImport("magnification")] static extern bool MagUninitialize();
    [DllImport("magnification")] static extern bool MagShowSystemCursor(bool show);
    [DllImport("user32")] static extern bool IsWindow(IntPtr w);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr w, out Win.Rect r);
    [DllImport("user32")] static extern bool ClipCursor(ref Win.Rect r);
    [DllImport("user32")] static extern bool ClipCursor(IntPtr none);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr w, uint key, byte alpha, uint flags);
    [DllImport("user32")] static extern bool GetWindowPlacement(IntPtr w, [In, Out] Placement p);
    [DllImport("user32")] static extern bool SetWindowPlacement(IntPtr w, [In] Placement p);
}
