using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

sealed class Options
{
    public volatile int Multiply = 2, Sharp = 5, GamePercent = 100;   // Sharp: 0 to 10
    public volatile bool ShowFps = true, Light;
}

// A click-through window over the whole monitor that shows the game bigger and with extra frames.
// It only looks at the game's picture, the way a recorder does: nothing is injected into the game.
sealed class Scaler : Form
{
    readonly IntPtr game;
    readonly Options opt;
    readonly Rectangle screen;
    readonly int refresh;
    readonly Gpu gpu;
    readonly IDXGISwapChain1 chain;
    readonly ID3D11RenderTargetView back;
    readonly IDirect3DDevice winrtDevice;
    readonly Direct3D11CaptureFramePool pool;
    readonly GraphicsCaptureSession session;
    readonly AutoResetEvent arrived = new(false);
    readonly System.Windows.Forms.Timer watch = new() { Interval = 50 };
    readonly Thread thread;
    readonly Placement before = new();
    readonly bool resized;
    Windows.Graphics.SizeInt32 poolSize;
    volatile bool stop, showing;
    bool cursorHidden;
    public string Error;                 // why it stopped by itself, if it did
    public volatile string Rate = "", Hint = "";     // Hint: something the user should know while it runs

    public Scaler(IntPtr game, Options opt)
    {
        this.game = game; this.opt = opt;
        var monitor = Screen.FromHandle(game);
        screen = monitor.Bounds;
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        refresh = EnumDisplaySettings(monitor.DeviceName, -1, ref mode) && mode.Frequency > 1 ? mode.Frequency : 60;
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
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var p));
                winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(p);
                Marshal.Release(p);
            }
            using (var buffer = chain.GetBuffer<ID3D11Texture2D>(0)) back = gpu.Device.CreateRenderTargetView(buffer);

            var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            var abi = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>().CreateForWindow(game, ref iid);
            var item = GraphicsCaptureItem.FromAbi(abi);
            Marshal.Release(abi);
            poolSize = item.Size;
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, poolSize);
            pool.FrameArrived += (_, _) => arrived.Set();
            session = pool.CreateCaptureSession(item);
            const string type = "Windows.Graphics.Capture.GraphicsCaptureSession";
            if (ApiInformation.IsPropertyPresent(type, "IsBorderRequired")) session.IsBorderRequired = false;
            if (ApiInformation.IsPropertyPresent(type, "MinUpdateInterval")) session.MinUpdateInterval = TimeSpan.FromMilliseconds(1);   // otherwise Windows stops at 60 FPS
            session.IsCursorCaptureEnabled = false;   // the pointer is drawn by DrawPointer
            session.StartCapture();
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
        get { var c = base.CreateParams; c.ExStyle |= 0x080800A8; return c; }   // no-activate, layered, tool window, click-through, topmost
    }
    protected override bool ShowWithoutActivation => true;

    void ShrinkGame()
    {
        ShowWindow(game, 9);   // leave maximized, or the size cannot change
        GetWindowRect(game, out var o); GetClientRect(game, out var c);
        int w = screen.Width * opt.GamePercent / 100 + (o.R - o.L) - c.R, h = screen.Height * opt.GamePercent / 100 + (o.B - o.T) - c.B;
        SetWindowPos(game, IntPtr.Zero, screen.X + (screen.Width - w) / 2, screen.Y + (screen.Height - h) / 2, w, h, 0x14);
    }

    // Covers the screen only while the game is in front, so Alt+Tab always works.
    void Watch()
    {
        if (!IsWindow(game)) { Finish("El juego se cerró"); return; }
        if (Error != null) { Finish(Error); return; }
        if (!IsIconic(game) && Screen.FromHandle(game).Bounds != screen) { Finish("Cambió la pantalla: empieza otra vez"); return; }
        bool front = GetForegroundWindow() == game && !IsIconic(game) && ClientOnScreen(out _);
        if (front != showing)
        {
            showing = front;
            if (front) { ShowWindow(Handle, 4); SetWindowPos(Handle, -1, screen.X, screen.Y, screen.Width, screen.Height, 0x10); }
            else ShowWindow(Handle, 0);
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

    bool ClientOnScreen(out Rect r)
    {
        var p = new Point();
        bool ok = GetClientRect(game, out r) && ClientToScreen(game, ref p);
        r.L = p.X; r.T = p.Y; r.R += p.X; r.B += p.Y;
        return ok && r.R - r.L >= 64 && r.B - r.T >= 64;
    }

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
                for (var f = pool.TryGetNextFrame(); f != null; f = pool.TryGetNextFrame()) { if (frame != null) { frame.Dispose(); late++; } frame = f; real++; }
                if (frame == null) continue;
                any = true;
                using (frame)
                {
                    if (frame.ContentSize.Width != poolSize.Width || frame.ContentSize.Height != poolSize.Height)
                    {
                        poolSize = frame.ContentSize; ready = false;
                        if (poolSize.Width > 0 && poolSize.Height > 0) pool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, poolSize);
                        continue;
                    }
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
        catch (Exception e) { Error = "Se paró por un error: " + e.Message; }
        finally { timeEndPeriod(1); }
    }

    bool fresh;

    // Copies the game's picture, without title bar or borders, into the pipeline.
    bool TakeGame(Direct3D11CaptureFrame frame)
    {
        if (!ClientOnScreen(out var c) || DwmGetWindowAttribute(game, 9, out var o, 16) != 0) return false;
        int x = Math.Max(0, c.L - o.L), y = Math.Max(0, c.T - o.T);
        int w = Math.Min(c.R - c.L, poolSize.Width - x), h = Math.Min(c.B - c.T, poolSize.Height - y);
        if (w < 64 || h < 64) return false;
        fresh = gpu.SetSource(w, h);
        gpu.NextFrame();
        var iid = typeof(ID3D11Texture2D).GUID;
        using var surface = frame.Surface;
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        using var tex = new ID3D11Texture2D(access.GetInterface(ref iid));
        Marshal.ReleaseComObject(access);   // dozens per second: too many to leave to the garbage collector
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
        session?.Dispose(); pool?.Dispose(); back?.Dispose(); chain?.Dispose(); gpu?.Dispose(); winrtDevice?.Dispose();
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

    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] class Placement { public int Length = 44, Flags, Show, MinX, MinY, MaxX, MaxY, L, T, R, B; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public short Spec, Driver, Size, Extra; public int Fields, X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YRes, TT, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public short LogPixels; public int Bits, Width, Height, DisplayFlags, Frequency, A, B, C, D, E, F, G, H;
    }
    [ComImport, System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop { IntPtr CreateForWindow(IntPtr window, ref Guid iid); }
    [ComImport, System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { IntPtr GetInterface(ref Guid iid); }
    struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public Point At; }
    struct IconInfo { public int IsIcon, X, Y; public IntPtr Mask, Color; }
    [DllImport("user32")] static extern bool GetCursorInfo(ref CursorInfo c);
    [DllImport("user32")] static extern bool GetIconInfo(IntPtr icon, out IconInfo i);
    [DllImport("user32")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("d3d11")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, out IntPtr device);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr w, int what, out Rect r, int size);
    [DllImport("winmm")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm")] static extern uint timeEndPeriod(uint ms);
    [DllImport("magnification")] static extern bool MagInitialize();
    [DllImport("magnification")] static extern bool MagUninitialize();
    [DllImport("magnification")] static extern bool MagShowSystemCursor(bool show);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool IsWindow(IntPtr w);
    [DllImport("user32")] static extern bool IsIconic(IntPtr w);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr w, int how);
    [DllImport("user32")] static extern bool GetClientRect(IntPtr w, out Rect r);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr w, out Rect r);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr w, ref Point p);
    [DllImport("user32")] static extern bool ClipCursor(ref Rect r);
    [DllImport("user32")] static extern bool ClipCursor(IntPtr none);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr w, uint key, byte alpha, uint flags);
    [DllImport("user32")] static extern bool GetWindowPlacement(IntPtr w, [In, Out] Placement p);
    [DllImport("user32")] static extern bool SetWindowPlacement(IntPtr w, [In] Placement p);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DevMode d);
}
