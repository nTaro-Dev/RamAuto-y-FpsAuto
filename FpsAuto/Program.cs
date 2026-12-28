using System.Runtime.InteropServices;
using System.Text;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--test") return SelfTest.Run(args);
        using var only = new Mutex(true, "FpsAuto.SingleInstance", out bool first);
        if (!first) { MessageBox.Show("FpsAuto ya está abierto.", "FpsAuto"); return 0; }
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Trouble.Tell(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Trouble.Tell((Exception)e.ExceptionObject);
        Application.SetColorMode(SystemColorMode.Dark);
        try { Application.Run(new MainWindow()); }
        catch (Exception e) { Trouble.Tell(e); return 1; }
        return 0;
    }
}

sealed class MainWindow : Form
{
    const int W = 420, Pad = 14, In = 28, HeroY = 14, PickY = 126, TickY = 354, StartY = 474, HelpY = 530, H = 630;   // In: where the content of a card starts
    static readonly string SettingsFile = Path.Combine(AppContext.BaseDirectory, "ajustes.txt");
    static readonly int[] Percents = { 100, 75, 67, 50 }, Sharps = { 0, 3, 5, 8 };
    readonly Options opt = new();
    readonly Font big, head, body, small;
    readonly BigButton start;
    const string Updates = "https://github.com/nTaro-Dev/RamAuto-y-FpsAuto/releases/latest";
    readonly ToolTip tips = new();
    readonly System.Windows.Forms.Timer tick = new() { Interval = 500 };
    Scaler scaler;
    string title = "Listo", detail = "", playing = "";
    readonly Toggle counting;
    Counter counter;
    bool hotkey;

    public MainWindow()
    {
        ReadSettings(opt);
        Ui.Scale = DeviceDpi / 96f;
        big = Ui.F(26, true); head = Ui.F(13, true); body = Ui.F(13); small = Ui.F(12);
        Text = "FpsAuto"; try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch (Exception e) when (e is ArgumentException or IOException) { }   // from a network folder
        AutoScaleMode = AutoScaleMode.None; ClientSize = new Size(Ui.S(W), Ui.S(H));
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        BackColor = Ui.Back; DoubleBuffered = true;

        Pick(0, "Fotogramas generados", "Crea imágenes intermedias para que se vea más fluido", opt.Multiply - 1, i => opt.Multiply = i + 1, "No", "x2", "x3", "x4");
        Pick(1, "Resolución del juego", "Más baja: más FPS reales. Se aplica al empezar", Math.Max(0, Array.IndexOf(Percents, opt.GamePercent)), i => opt.GamePercent = Percents[i], "Normal", "75 %", "67 %", "50 %");
        Pick(2, "Nitidez", "Recupera detalle al agrandar la imagen", Array.IndexOf(Sharps, Sharps.MinBy(v => Math.Abs(v - opt.Sharp))), i => opt.Sharp = Sharps[i], "No", "Baja", "Media", "Alta");
        Switch(TickY + 6, "Modo ligero", "Para PC con gráfica floja: gasta la mitad al generar fotogramas", opt.Light, v => opt.Light = v);
        Switch(TickY + 38, "Mostrar los FPS en el juego", "Arriba a la izquierda: FPS del juego → FPS en pantalla", opt.ShowFps, v => opt.ShowFps = v);
        counting = Switch(TickY + 70, "Contador de FPS universal (Ctrl+Alt+F)", "Muestra los FPS de la ventana que estés usando, sea juego o app", opt.Counter, v => { opt.Counter = v; Count(v); });

        start = new BigButton { Text = "Empezar en 3 segundos", Font = Ui.F(14, true), BackColor = Ui.Back, Cursor = Cursors.Hand, Bounds = Box(Pad, StartY, W - 2 * Pad, 44) };
        Controls.Add(start);
        start.Click += async (_, _) =>
        {
            if (scaler != null) { Stop(); return; }
            start.Enabled = false;
            for (int i = 3; i > 0; i--) { Say($"Empieza en {i}…", "Cambia ahora a la ventana del juego"); await Task.Delay(1000); if (IsDisposed) return; }
            start.Enabled = true;
            if (scaler == null) Begin();
        };
        var link = new LinkLabel { Text = "Versión " + typeof(MainWindow).Assembly.GetName().Version.ToString(2) + " · Actualizaciones", Font = small, BackColor = Ui.Card, LinkColor = Ui.Soft, ActiveLinkColor = Ui.Bright,
            LinkBehavior = LinkBehavior.HoverUnderline, TextAlign = ContentAlignment.MiddleRight, Bounds = Box(W - In - 180, HeroY + 74, 180, 20) };
        link.LinkClicked += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updates) { UseShellExecute = true });
        tips.SetToolTip(link, "Abre la página de descargas en el navegador");
        Controls.Add(link);
        tick.Tick += (_, _) => { if (scaler != null && scaler.Rate != "") Say(scaler.Rate, scaler.Hint != "" ? scaler.Hint : playing); };
        tick.Start();
    }

    static Rectangle Box(int x, int y, int w, int h) => new(Ui.S(x), Ui.S(y), Ui.S(w), Ui.S(h));

    void Pick(int row, string name, string tip, int at, Action<int> changed, params string[] items)
    {
        int w = (W - 2 * In) / items.Length;
        var group = new Panel { Bounds = Box(In, PickY + 34 + row * 70, w * items.Length, 34), BackColor = Ui.Raised, AccessibleName = name, AccessibleRole = AccessibleRole.Grouping };
        using (var p = new System.Drawing.Drawing2D.GraphicsPath())
        {
            int d = Ui.S(18), right = group.Width - d, bottom = group.Height - d;
            p.AddArc(0, 0, d, d, 180, 90); p.AddArc(right, 0, d, d, 270, 90); p.AddArc(right, bottom, d, d, 0, 90); p.AddArc(0, bottom, d, d, 90, 90);
            group.Region = new Region(p);
        }
        for (int i = 0; i < items.Length; i++)
        {
            int me = i;
            var c = new Choice { Text = items[i], AccessibleName = name + ": " + items[i], Font = head, Bounds = Box(i * w, 0, w, 34), Checked = i == at, Cursor = Cursors.Hand };
            c.CheckedChanged += (_, _) => { if (c.Checked) { changed(me); Save(); } };
            tips.SetToolTip(c, tip);
            group.Controls.Add(c);
        }
        Controls.Add(group);
    }

    Toggle Switch(int y, string text, string tip, bool on, Action<bool> changed)
    {
        var c = new Toggle { Text = text, Checked = on, Font = body, BackColor = Ui.Card, Bounds = Box(In, y, W - 2 * In, 32), Cursor = Cursors.Hand };
        c.CheckedChanged += (_, _) => { changed(c.Checked); Save(); };
        tips.SetToolTip(c, tip);
        Controls.Add(c);
        return c;
    }

    void Count(bool on)
    {
        counter?.Close(); counter = null;
        if (!on) return;
        try { counter = new Counter(() => scaler != null); }   // while scaling, the FPS are already in the picture
        catch (Exception e) { counting.Checked = false; Trouble.Tell(e); }
    }

    void Say(string what, string more)
    {
        if (title == what && detail == more) return;
        title = what; detail = more; AccessibleDescription = what + ". " + more;
        Invalidate();
    }

    void Ready() => Say("Listo", hotkey ? "Entra al juego y pulsa Ctrl+Alt+S" : "Otro programa usa Ctrl+Alt+S: usa el botón");

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        foreach (var (y, end) in new[] { (HeroY, PickY - 12), (PickY, TickY - 12), (TickY, StartY - 12), (HelpY, H - Pad) }) Ui.Fill(g, Ui.Card, Box(Pad, y, W - 2 * Pad, end - y), Ui.S(14));
        Ui.Text(g, title, big, scaler != null ? Ui.Accent : Ui.Bright, Box(In, HeroY + 12, W - 2 * In, 36));
        Ui.Text(g, detail, body, Ui.Soft, Box(In, HeroY + 50, W - 2 * In, 22));
        string[] names = { "Fotogramas generados", "Resolución del juego", "Nitidez" }, hints = { "más fluidez", "más FPS reales", "más detalle" };
        for (int i = 0; i < 3; i++)
        {
            Ui.Text(g, names[i], head, Ui.Bright, Box(In, PickY + 9 + i * 70, 220, 22));
            Ui.Text(g, hints[i], small, Ui.Soft, Box(W - In - 130, PickY + 9 + i * 70, 130, 22), TextFormatFlags.Right);
        }
        string[] steps = { "Pon el juego en modo ventana, no en pantalla completa", "Entra al juego y pulsa Ctrl+Alt+S", "Pulsa Ctrl+Alt+S otra vez para parar" };
        for (int i = 0; i < 3; i++)
        {
            Ui.Text(g, (i + 1).ToString(), head, Ui.Accent, Box(In, HelpY + 10 + i * 22, 18, 22));
            Ui.Text(g, steps[i], small, Ui.Soft, Box(In + 18, HelpY + 10 + i * 22, W - 2 * In - 18, 22));
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        hotkey = RegisterHotKey(Handle, 1, 0x4003, (uint)Keys.S);
        RegisterHotKey(Handle, 2, 0x4003, (uint)Keys.F);
        Ready();
        if (opt.Counter && counter == null) Count(true);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x0312 && m.WParam == 2) counting.Checked = !counting.Checked;
        else if (m.Msg == 0x0312) { if (scaler != null) Stop(); else if (start.Enabled) Begin(); }
    }

    void Begin()
    {
        var game = Win.GetForegroundWindow();
        if (!Win.IsApp(game)) { Say("Falta el juego", "Primero entra en la ventana del juego"); return; }
        try { scaler = new Scaler(game, opt); }
        catch (Exception e) { Say("No se pudo", "No se puede escalar esa ventana"); Trouble.Tell(e); return; }
        var name = new StringBuilder(128);
        GetWindowText(game, name, 128);
        playing = name.ToString();
        Say("Empezando…", playing);
        start.Text = "Parar"; start.Quiet = true;
        scaler.FormClosed += (o, _) =>
        {
            scaler = null;
            start.Text = "Empezar en 3 segundos"; start.Quiet = false;
            if (((Scaler)o).Error is string why) Say("Parado", why); else Ready();
            if (((Scaler)o).Failure is Exception f) BeginInvoke(() => Trouble.Tell(f));
        };
    }

    void Stop() => scaler.Close();

    protected override void OnFormClosing(FormClosingEventArgs e) { scaler?.Close(); counter?.Close(); base.OnFormClosing(e); }

    static void ReadSettings(Options o)
    {
        o.Light = WeakGpu();
        try
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (var line in File.ReadAllLines(SettingsFile))
            {
                var kv = line.Split('=', 2);
                if (kv.Length < 2 || !int.TryParse(kv[1], out int n)) continue;
                switch (kv[0])
                {
                    case "generar": o.Multiply = Math.Clamp(n, 1, 4); break;
                    case "resolucion": if (Percents.Contains(n)) o.GamePercent = n; break;
                    case "nitidez": o.Sharp = Math.Clamp(n, 0, 10); break;
                    case "ligero": o.Light = n != 0; break;
                    case "fps": o.ShowFps = n != 0; break;
                    case "contador": o.Counter = n != 0; break;
                }
            }
        }
        catch (IOException) { }
    }

    void Save()
    {
        try { File.WriteAllLines(SettingsFile, new[] { "generar=" + opt.Multiply, "resolucion=" + opt.GamePercent, "nitidez=" + opt.Sharp, "ligero=" + (opt.Light ? 1 : 0), "fps=" + (opt.ShowFps ? 1 : 0), "contador=" + (opt.Counter ? 1 : 0) }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Built-in graphics have little or no memory of their own.
    static bool WeakGpu()
    {
        using var f = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
        if (f.EnumAdapters1(0, out var a).Failure) return true;
        using (a) return (ulong)a.Description1.DedicatedVideoMemory < 2UL << 30;
    }

    [DllImport("user32")] static extern bool RegisterHotKey(IntPtr w, int id, uint modifiers, uint key);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder text, int max);
}
