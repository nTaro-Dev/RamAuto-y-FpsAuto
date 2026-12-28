// RamAuto: tray meter that trims idle apps by itself when RAM goes red. Admin rights only if the user turns them on.
// Build: csc /codepage:65001 /target:winexe /optimize /win32icon:RamAuto.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll RamAuto.cs
// Check: RamAuto.exe --test   (exit code 0 = good)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("RamAuto")]
[assembly: AssemblyDescription("Limpia la RAM de las apps en segundo plano")]
[assembly: AssemblyVersion("3.2.0.0")]

static class RamAuto
{
    const int Warn = 80;                        // percent of RAM in use
    static int Red = 90;                        // the user's limit: cleaning starts here
    static bool autoOn = true;
    const long MinWorkingSet = 50L << 20;       // smaller processes are not worth the page faults
    static readonly TimeSpan RecentlyUsed = TimeSpan.FromMinutes(10), Rest = TimeSpan.FromMinutes(30);
    // Never touched: Roblox (anti-cheat), and work that keeps running in the background.
    static readonly string[] Skip = { "roblox", "blender", "python", "comfyui", "medalencoder", "obs64", "ramauto", "fpsauto" };   // FpsAuto works behind the game, so it never looks "in use"
    // Only reachable in admin mode: core Windows, sound, antivirus and anti-cheat.
    static readonly string[] Core = { "system", "registry", "memory compression", "secure system", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "dwm", "audiodg", "msmpeng",
        "vgc", "easyanticheat", "beservice", "faceit" };
    static readonly bool IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static bool dropAdmin;                      // restart without admin rights after closing
    const int Samples = 120;                    // two minutes of graph
    static readonly Queue<int> loads = new Queue<int>();
    static int deepBusy, wait = 3;              // wait: minutes until the next automatic cleaning
    const string Updates = "https://github.com/nTaro-Dev/RamAuto-y-FpsAuto/releases/latest";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [StructLayout(LayoutKind.Sequential)]
    internal class MemStatus { public uint Size = 64, Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, Ext; }
    [DllImport("kernel32")] static extern bool GlobalMemoryStatusEx([In, Out] MemStatus m);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("psapi")] static extern bool EmptyWorkingSet(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr w, out int pid);
    [DllImport("user32")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32")] static extern bool SetProcessDPIAware();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder path, ref int size);
    [DllImport("shell32")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32")] static extern bool RegisterHotKey(IntPtr w, int id, uint modifiers, uint key);
    [DllImport("kernel32", EntryPoint = "K32GetProcessMemoryInfo")] static extern bool GetProcessMemoryInfo(IntPtr h, ref MemCounters c, int size);
    [DllImport("kernel32")] static extern bool SetSystemFileCacheSize(IntPtr min, IntPtr max, int flags);
    [DllImport("ntdll")] static extern int RtlAdjustPrivilege(int privilege, bool enable, bool thread, out bool was);
    [DllImport("ntdll")] static extern int NtSetSystemInformation(int what, ref int command, int size);
    [DllImport("ntdll")] static extern int NtSetSystemInformation(int what, ref Combine data, int size);
    [DllImport("ntdll")] static extern int NtSetSystemInformation(int what, IntPtr data, int size);
    [StructLayout(LayoutKind.Sequential)] struct Combine { public IntPtr Event, Pages; public long Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct MemCounters { public int Size, Faults; public IntPtr PeakWs, Ws, A, B, C, D, Page, PeakPage, Private, PrivateWs; public long Shared; }
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr w, int attribute, ref int value, int size);

    static readonly Dictionary<string, DateTime> lastUsed = new Dictionary<string, DateTime>();
    static readonly string LogFile = Path.Combine(Application.StartupPath, "log.txt"), SettingsFile = Path.Combine(Application.StartupPath, "ajustes.txt");
    static readonly HashSet<string> never = new HashSet<string>();                                   // apps the user excluded
    static readonly Dictionary<string, DateTime> resting = new Dictionary<string, DateTime>();       // apps that took their RAM straight back
    static readonly List<Trim> trims = new List<Trim>();
    static DateTime checkTrims = DateTime.MaxValue;
    class Trim { public int Pid; public string Name; public long Before; }
    class AppUse { public string Name, Path; public long Bytes; public int Count; }
    static NotifyIcon tray;
    static MainWindow win;
    static DateTime nextAuto = DateTime.MinValue;
    static int shown = -1;

    static MemStatus Mem() { var m = new MemStatus(); GlobalMemoryStatusEx(m); return m; }

    static void NoteForeground()
    {
        int pid;
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        try { using (var p = Process.GetProcessById(pid)) lastUsed[p.ProcessName.ToLowerInvariant()] = DateTime.UtcNow; }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    static bool ShouldSkip(string name, DateTime now, bool auto)
    {
        name = name.ToLowerInvariant();
        if (never.Contains(name)) return true;
        foreach (var s in Skip.Concat(Core)) if (name.StartsWith(s)) return true;
        DateTime t;
        if (auto && resting.TryGetValue(name, out t) && now < t) return true;
        return lastUsed.TryGetValue(name, out t) && now - t < RecentlyUsed;
    }

    // Admin mode: no second copy needed. Runs apart because writing pages to disk can take a while.
    static void DeepHere(Action<int> done)
    {
        if (Interlocked.Exchange(ref deepBusy, 1) == 1) { done(0); return; }
        ThreadPool.QueueUserWorkItem(delegate
        {
            int failed = Deep();
            deepBusy = 0;
            try { win.BeginInvoke(done, failed); } catch (InvalidOperationException) { }   // closed meanwhile
        });
    }

    // If little came back, the RAM is really in use: wait longer each time instead of thrashing the disk.
    static int NextWait(int before, long gained) { return gained >= 300 ? 3 : Math.Min(60, Math.Max(15, before * 2)); }

    // A game or video fills the screen. Windows' caches can wait: cleaning them could cause a hitch.
    static bool FullScreen() { int state; return SHQueryUserNotificationState(out state) == 0 && state >= 2 && state <= 4; }

    static bool CameBack(long before, long now) { return now > before / 10 * 7; }

    // A minute after cleaning: apps that already took their RAM back were using it. Cleaning them again only slows the PC.
    static void CheckTrims()
    {
        if (DateTime.UtcNow < checkTrims) return;
        checkTrims = DateTime.MaxValue;
        foreach (var app in trims.GroupBy(t => t.Name))
        {
            long now = 0;
            foreach (var t in app)
                try { using (var p = Process.GetProcessById(t.Pid)) if (p.ProcessName.ToLowerInvariant() == t.Name) now += p.WorkingSet64; }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            if (CameBack(app.Sum(t => t.Before), now)) resting[app.Key] = DateTime.UtcNow + Rest;
        }
        trims.Clear();
    }

    // Biggest apps first, all processes of one app added up. Same figure as Task Manager (private working set).
    static List<AppUse> TopApps(int max)
    {
        var apps = new Dictionary<string, AppUse>();
        int session;
        using (var me = Process.GetCurrentProcess()) session = me.SessionId;
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.SessionId != session) continue;
                    var c = new MemCounters();
                    c.Size = Marshal.SizeOf(c);
                    long bytes = 0;
                    string path = null;
                    var h = OpenProcess(0x1000, false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        if (GetProcessMemoryInfo(h, ref c, c.Size)) bytes = (long)c.PrivateWs;
                        int length = 1024;
                        var full = new StringBuilder(length);
                        if (!apps.ContainsKey(p.ProcessName) && QueryFullProcessImageName(h, 0, full, ref length)) path = full.ToString();
                        CloseHandle(h);
                    }
                    if (bytes == 0) bytes = p.WorkingSet64;   // Windows older than 10 22H2
                    AppUse a;
                    if (!apps.TryGetValue(p.ProcessName, out a)) apps[p.ProcessName] = a = new AppUse { Name = p.ProcessName, Path = path };
                    a.Bytes += bytes; a.Count++;
                }
                catch (InvalidOperationException) { }
            }
        return apps.Values.OrderByDescending(a => a.Bytes).Take(max).ToList();
    }

    static void ReadSettings(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var kv = line.Split(new[] { '=' }, 2);
            int n;
            if (kv.Length < 2) continue;
            if (kv[0] == "limite" && int.TryParse(kv[1], out n)) Red = Math.Max(60, Math.Min(95, n));
            if (kv[0] == "auto") autoOn = kv[1] != "0";
            if (kv[0] == "excluir") foreach (var a in kv[1].Split(',')) if (a.Trim() != "") never.Add(a.Trim().ToLowerInvariant());
        }
    }

    static void SaveSettings()
    {
        try { File.WriteAllLines(SettingsFile, new[] { "limite=" + Red, "auto=" + (autoOn ? 1 : 0), "excluir=" + string.Join(",", never) }); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Windows' own caches. Runs in a short-lived elevated copy. Returns how many steps failed.
    // Left out on purpose: emptying every working set (it hits the open game too) and the full standby list (already counts as available).
    static int Deep()
    {
        var before = Mem();
        bool was;
        RtlAdjustPrivilege(5, true, false, out was);    // SeIncreaseQuota
        RtlAdjustPrivilege(13, true, false, out was);   // SeProfileSingleProcess
        int failed = 0, flush = 3, lowPriority = 5;
        var combine = new Combine();
        if (!SetSystemFileCacheSize((IntPtr)(-1), (IntPtr)(-1), 0)) failed++;
        if (NtSetSystemInformation(155, IntPtr.Zero, 0) < 0) failed++;                              // registry cache
        if (NtSetSystemInformation(130, ref combine, Marshal.SizeOf(combine)) < 0) failed++;        // merge identical pages
        if (NtSetSystemInformation(80, ref flush, 4) < 0) failed++;                                 // write modified pages to disk
        if (NtSetSystemInformation(80, ref lowPriority, 4) < 0) failed++;                           // oldest standby pages
        if (failed < 5) WriteLog("profunda", before, 0);
        return failed;
    }

    // Returns MB gained.
    static long Clean(string why)
    {
        NoteForeground();
        var before = Mem();
        int count = 0, session;
        trims.Clear();
        using (var me = Process.GetCurrentProcess()) session = me.SessionId;
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                long size; string name;
                try { if ((!IsAdmin && p.SessionId != session) || (size = p.WorkingSet64) < MinWorkingSet || ShouldSkip(name = p.ProcessName, DateTime.UtcNow, why == "auto")) continue; }
                catch (InvalidOperationException) { continue; }   // exited meanwhile
                var h = OpenProcess(0x1100, false, p.Id);         // SET_QUOTA | QUERY_LIMITED_INFORMATION
                if (h == IntPtr.Zero) continue;
                if (EmptyWorkingSet(h)) { count++; trims.Add(new Trim { Pid = p.Id, Name = name.ToLowerInvariant(), Before = size }); }
                CloseHandle(h);
            }
        checkTrims = DateTime.UtcNow.AddSeconds(60);
        return WriteLog(why, before, count);
    }

    static long WriteLog(string why, MemStatus before, int count)
    {
        Thread.Sleep(500);
        var after = Mem();
        long gained = ((long)after.Avail - (long)before.Avail) >> 20;
        try
        {
            if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 200000) File.Delete(LogFile);
            lock (loads) File.AppendAllText(LogFile, string.Format("{0:yyyy-MM-dd HH:mm:ss} {1}: {2}% -> {3}%, {4:+#;-#;0} MB, {5} apps\r\n",
                DateTime.Now, why, before.Load, after.Load, gained, count));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return gained;
    }

    static Color LoadColor(int load) { return load >= Red ? Color.Firebrick : load >= Warn ? Color.DarkOrange : Color.SeaGreen; }

    static void DrawTray(int load)
    {
        if (load == shown) return;
        shown = load;
        using (var bmp = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.Clear(LoadColor(load));
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.DrawString(Math.Min(load, 99).ToString(), font, Brushes.White, new RectangleF(-4, 0, 40, 32), center);
            }
            var h = bmp.GetHicon();
            var old = tray.Icon;
            tray.Icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            win.Icon = tray.Icon;
            if (old != null) old.Dispose();
        }
    }

    static void Tick()
    {
        NoteForeground();
        CheckTrims();
        var m = Mem();
        DrawTray((int)m.Load);
        loads.Enqueue((int)m.Load);
        if (loads.Count > Samples) loads.Dequeue();
        tray.Text = string.Format("RamAuto" + (IsAdmin ? " (admin)" : "") + ": {0}% en uso, {1:N1} GB libres", m.Load, m.Avail / 1073741824.0);
        if (win.Visible && DateTime.Now.Second % 2 == 0) win.ShowStats(m);
        if (!autoOn || m.Load < Red || DateTime.UtcNow < nextAuto) return;
        wait = NextWait(wait, Clean("auto"));
        nextAuto = DateTime.UtcNow.AddMinutes(wait);
        if (IsAdmin && !FullScreen()) DeepHere(delegate { });
    }

    static string ExeIn(string command) { return command.StartsWith("\"") && command.IndexOf('"', 1) > 0 ? command.Substring(1, command.IndexOf('"', 1) - 1) : command; }

    // The copy of RamAuto that Windows starts, which may not be this one. Null when none.
    static string StartupExe()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            var command = k == null ? null : k.GetValue("RamAuto") as string;
            return command == null ? null : ExeIn(command);
        }
    }

    static bool StartsWithWindows
    {
        get { return string.Equals(StartupExe(), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase); }
        set
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) k.SetValue("RamAuto", "\"" + Application.ExecutablePath + "\" --tray"); else k.DeleteValue("RamAuto", false);
        }
    }

    static readonly Color Back = Color.FromArgb(16, 16, 20), Card = Color.FromArgb(27, 27, 33), Raised = Color.FromArgb(48, 48, 57), Soft = Color.FromArgb(158, 158, 170), Bright = Color.FromArgb(240, 240, 244);
    static float scale = 1;   // display scaling: 1 at 100%, 1.5 at 150%
    static int S(int v) { return (int)Math.Round(v * scale); }
    static Font F(float px, FontStyle style) { return new Font(style == FontStyle.Bold ? "Segoe UI Semibold" : "Segoe UI", px * scale, FontStyle.Regular, GraphicsUnit.Pixel); }
    static Color UiColor(int load) { return load >= Red ? Color.FromArgb(255, 99, 99) : load >= Warn ? Color.FromArgb(255, 170, 76) : Color.FromArgb(74, 210, 140); }

    static GraphicsPath Pill(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Fill(Graphics g, Color c, int x, int y, int w, int h, int radius)
    {
        using (var path = Pill(new Rectangle(x, y, w, h), radius))
        using (var brush = new SolidBrush(c)) g.FillPath(brush, path);
    }

    // Still a real CheckBox, so keyboard and screen readers work; only the drawing changes.
    class Toggle : CheckBox
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width - S(44), Height), Bright,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
            var r = new Rectangle(Width - S(37), (Height - S(20)) / 2, S(36), S(20));
            using (var path = Pill(r, r.Height / 2))
            using (var fill = new SolidBrush(Checked ? UiColor(0) : Raised))
            {
                g.FillPath(fill, path);
                if (Focused && ShowFocusCues) using (var pen = new Pen(Color.White, S(2))) g.DrawPath(pen, path);
            }
            int k = S(14), gap = (r.Height - k) / 2;
            using (var knob = new SolidBrush(Checked ? Color.White : Soft)) g.FillEllipse(knob, Checked ? r.Right - k - gap : r.Left + gap, r.Top + gap, k, k);
        }
    }

    class SlimButton : Button
    {
        public bool Primary;
        bool hover;
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var color = Primary && Enabled ? UiColor(0) : Raised;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Pill(new Rectangle(0, 0, Width - 1, Height - 1), Math.Min(S(10), Height / 2 - 1)))
            using (var fill = new SolidBrush(hover && Enabled ? ControlPaint.Light(color, 0.25f) : color))
            {
                g.FillPath(fill, path);
                if (Focused && ShowFocusCues) using (var pen = new Pen(Color.White, S(2))) g.DrawPath(pen, path);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, !Enabled ? Soft : Primary ? Back : Bright, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    class SmoothList : ListView { public SmoothList() { DoubleBuffered = true; } }

    class MainWindow : Form
    {
        const int W = 380, Pad = 14, In = 28, Inner = W - 2 * In, Rows = 5, RowH = 28;   // In: where the content of a card starts
        const int HeroY = 14, ButtonsY = 158, AppsY = 208, SetY = 406, LogY = 524, H = 626;
        static readonly Regex Line = new Regex(@"^(\d{4})-(\d\d)-(\d\d) (\d\d:\d\d):\d\d (\w+): (\d+)% -> (\d+)%, ([+-]?\d+) MB");
        static readonly Dictionary<string, KeyValuePair<string, Image>> looks = new Dictionary<string, KeyValuePair<string, Image>>();   // friendly name and icon
        readonly Font big = F(25, FontStyle.Bold), title = F(18, FontStyle.Bold), head = F(13, FontStyle.Bold), body = F(13, FontStyle.Regular), small = F(12, FontStyle.Regular);
        readonly List<Match> history = new List<Match>();
        readonly ToolTip tips = new ToolTip();
        readonly CheckBox auto, admin;
        readonly SlimButton deep;
        readonly ListView apps;
        MemStatus mem = Mem();
        bool quitting, hotkey;

        CheckBox Option(int y, string text, string tip, bool on)
        {
            var c = new Toggle { Left = S(In), Top = S(y), Width = S(Inner), Height = S(30), Text = text, Checked = on, Font = body, BackColor = Card, Cursor = Cursors.Hand };
            tips.SetToolTip(c, tip);
            Controls.Add(c);
            return c;
        }

        SlimButton Btn(int x, int y, int w, int h, string text, string tip, Color under)
        {
            var b = new SlimButton { Left = S(x), Top = S(y), Width = S(w), Height = S(h), Text = text, Font = head, BackColor = under, Cursor = Cursors.Hand };
            tips.SetToolTip(b, tip);
            Controls.Add(b);
            b.BringToFront();
            return b;
        }

        void MoveLimit(int by)
        {
            Red = Math.Max(60, Math.Min(95, Red + by));
            auto.Text = "Limpiar solo al " + Red + "%";
            wait = 3; nextAuto = DateTime.UtcNow.AddSeconds(5);   // a new limit starts afresh, once the user stops clicking
            SaveSettings();
            ShowStats(Mem());
        }

        public MainWindow()
        {
            Text = IsAdmin ? "RamAuto (administrador)" : "RamAuto";
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(W), S(H));
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Back;
            DoubleBuffered = true;

            int half = (W - 2 * Pad - 8) / 2;
            var clean = Btn(Pad, ButtonsY, half, 38, "Limpiar ahora", "Libera la RAM de las apps que no estás usando (Ctrl+Alt+L)", Back);
            clean.Primary = true;
            clean.Click += delegate
            {
                clean.Enabled = false; clean.Text = "Limpiando…"; clean.Refresh();
                Clean("manual");
                clean.Text = "Limpiar ahora"; clean.Enabled = true;
                Tick();
            };
            deep = Btn(Pad + half + 8, ButtonsY, half, 38, "Limpieza profunda", IsAdmin ? "Limpia las cachés de Windows" : "Limpia las cachés de Windows. Pide permiso de administrador", Back);
            deep.Click += delegate { StartDeep(); };

            apps = new SmoothList
            {
                Left = S(In - 6), Top = S(AppsY + 36), Width = S(Inner + 12), Height = S(Rows * RowH + 2), View = View.Details, HeaderStyle = ColumnHeaderStyle.None,
                FullRowSelect = true, MultiSelect = false, Scrollable = false, BorderStyle = BorderStyle.None, BackColor = Card, ForeColor = Bright, Font = body,
                SmallImageList = new ImageList { ImageSize = new Size(1, S(RowH)) }, OwnerDraw = true, Cursor = Cursors.Hand, AccessibleName = "Apps que más RAM usan"
            };
            apps.Columns.Add("App", S(Inner + 12));
            apps.DrawItem += DrawApp;
            apps.ContextMenuStrip = new ContextMenuStrip();
            apps.ContextMenuStrip.Opening += AppMenu;
            apps.MouseClick += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) apps.ContextMenuStrip.Show(apps, e.Location); };
            Controls.Add(apps);

            auto = Option(SetY + 8, "Limpiar solo al " + Red + "%", "Limpia sin preguntar cuando la RAM llega a ese punto", autoOn);
            auto.CheckedChanged += delegate { autoOn = auto.Checked; SaveSettings(); };
            Btn(W - In - 112, SetY + 11, 28, 24, "−", "Limpiar antes", Card).Click += delegate { MoveLimit(-5); };
            Btn(W - In - 80, SetY + 11, 28, 24, "+", "Limpiar más tarde", Card).Click += delegate { MoveLimit(5); };
            var boot = Option(SetY + 38, "Iniciar con Windows", "Arranca escondido junto al reloj, sin permisos de administrador", StartsWithWindows);
            boot.CheckedChanged += delegate { StartsWithWindows = boot.Checked; };
            admin = Option(SetY + 68, "Modo administrador", "También limpia servicios, apps de administrador y las cachés de Windows. Dura hasta que lo apagues o cierres RamAuto", IsAdmin);
            admin.CheckedChanged += delegate
            {
                if (admin.Checked == IsAdmin) return;
                if (IsAdmin) { dropAdmin = true; ExitNow(); return; }
                try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--admin") { Verb = "runas", UseShellExecute = true }).Dispose(); }
                catch (System.ComponentModel.Win32Exception) { admin.Checked = false; return; }   // the user said no
                ExitNow();
            };
        }

        void ExitNow() { tray.Visible = false; Quit(); }

        void StartDeep()
        {
            deep.Enabled = false; deep.Text = "Limpiando…";
            if (IsAdmin) { DeepHere(DeepDone); return; }
            Process p;
            try { p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--deep") { Verb = "runas", UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { DeepDone(0); return; }   // the user said no
            p.SynchronizingObject = this;
            p.Exited += delegate { DeepDone(p.ExitCode); p.Dispose(); };
            p.EnableRaisingEvents = true;
        }

        void DeepDone(int failed)
        {
            deep.Enabled = true; deep.Text = "Limpieza profunda";
            if (failed != 0) tray.ShowBalloonTip(3000, "RamAuto", "Windows no dejó limpiar " + failed + " de 5 cachés", ToolTipIcon.Warning);
            ShowStats(Mem());
        }

        // The name is fixed when the menu opens: rows can swap places while it is open.
        void AppMenu(object o, System.ComponentModel.CancelEventArgs e)
        {
            var menu = apps.ContextMenuStrip;
            menu.Items.Clear();
            e.Cancel = apps.SelectedItems.Count == 0;
            if (e.Cancel) return;
            string name = apps.SelectedItems[0].Name, key = name.ToLowerInvariant();
            var keep = new ToolStripMenuItem("No limpiar nunca " + name) { Checked = never.Contains(key) };
            keep.Click += delegate { if (!never.Remove(key)) never.Add(key); SaveSettings(); };
            menu.Items.Add(keep);
            var close = new ToolStripMenuItem("Cerrar " + name + "…") { Enabled = key != "explorer" && key != "ramauto" };
            close.Click += delegate
            {
                if (MessageBox.Show(this, "¿Cerrar " + name + "?\n\nGuarda antes lo que tengas abierto.", "RamAuto", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                bool asked = false;
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                        try { asked |= p.CloseMainWindow(); } catch (InvalidOperationException) { }
                if (!asked) MessageBox.Show(this, name + " no tiene ninguna ventana abierta. Ciérrala desde su icono junto al reloj o usa \"Forzar cierre\".", "RamAuto");
            };
            menu.Items.Add(close);
            string path = ((AppUse)apps.SelectedItems[0].Tag).Path;
            var kill = new ToolStripMenuItem("Forzar cierre de " + name + "…")
            {
                // Never for parts of Windows, nor when we could not tell what it is.
                Enabled = close.Enabled && path != null && !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
            };
            kill.Click += delegate
            {
                if (MessageBox.Show(this, "¿Forzar el cierre de " + name + "?\n\nSe pierde todo lo que no hayas guardado.", "RamAuto", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                bool denied = false;
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                        try { p.Kill(); }
                        catch (InvalidOperationException) { }   // already gone
                        catch (System.ComponentModel.Win32Exception) { denied = true; }
                if (denied) MessageBox.Show(this, "Windows no dejó cerrar parte de " + name + ". Prueba con el modo administrador.", "RamAuto");
                ShowStats(Mem());
            };
            menu.Items.Add(kill);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4);   // dark title bar; ignored by older Windows
            hotkey = RegisterHotKey(Handle, 1, 0x4003, (uint)Keys.L);   // Ctrl+Alt+L
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x0312) CleanAndTell("atajo");
        }

        void Write(Graphics g, string text, Font font, Color color, int x, int y, int width, TextFormatFlags align)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(S(x), S(y), S(width), S(24)), color,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        static KeyValuePair<string, Image> Look(AppUse a)
        {
            KeyValuePair<string, Image> look;
            if (looks.TryGetValue(a.Name, out look)) return look;
            string name = null; Image icon = null;
            try
            {
                if (a.Path != null)
                {
                    name = FileVersionInfo.GetVersionInfo(a.Path).FileDescription;
                    using (var i = Icon.ExtractAssociatedIcon(a.Path)) if (i != null) icon = i.ToBitmap();
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (UnauthorizedAccessException) { }
            return looks[a.Name] = new KeyValuePair<string, Image>(string.IsNullOrWhiteSpace(name) ? a.Name : name.Trim(), icon ?? SystemIcons.Application.ToBitmap());
        }

        void DrawApp(object o, DrawListViewItemEventArgs e)
        {
            var a = e.Item.Tag as AppUse;
            if (a == null) return;
            var g = e.Graphics;
            var r = new Rectangle(0, e.Bounds.Top, apps.ClientSize.Width, S(RowH));
            var look = Look(a);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (e.Item.Selected && apps.Focused) Fill(g, Raised, r.Left, r.Top + 1, r.Width - 1, r.Height - 2, S(7));
            g.DrawImage(look.Value, S(6), r.Top + (r.Height - S(18)) / 2, S(18), S(18));
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(g, look.Key + (never.Contains(a.Name.ToLowerInvariant()) ? " · protegida" : ""), body, new Rectangle(S(32), r.Top, S(150), r.Height), Bright, flags);
            int bar = S(68), x = S(192), y = r.Top + r.Height / 2 - S(3), full = (int)(bar * (double)a.Bytes / Math.Max(1, ((AppUse)apps.Items[0].Tag).Bytes));
            Fill(g, Raised, x, y, bar, S(6), S(3));
            Fill(g, UiColor(0), x, y, Math.Max(S(6), Math.Min(bar, full)), S(6), S(3));
            TextRenderer.DrawText(g, Amount(a.Bytes), body, new Rectangle(r.Width - S(74), r.Top, S(68), r.Height), Bright, flags | TextFormatFlags.Right);
        }

        static string Amount(long bytes) { return bytes >= 1L << 30 ? string.Format("{0:N1} GB", bytes / 1073741824.0) : (bytes >> 20) + " MB"; }

        void DrawGraph(Graphics g, Color color, Rectangle r)
        {
            var v = loads.ToArray();
            using (var limit = new Pen(Raised) { DashStyle = DashStyle.Dash }) { int y = r.Bottom - r.Height * Red / 100; g.DrawLine(limit, r.Left, y, r.Right, y); }
            if (v.Length < 2) return;
            var p = new PointF[v.Length];
            for (int i = 0; i < v.Length; i++) p[i] = new PointF(r.Right - (v.Length - 1 - i) * r.Width / (float)(Samples - 1), r.Bottom - r.Height * v[i] / 100f);
            using (var under = new SolidBrush(Color.FromArgb(40, color)))
                g.FillPolygon(under, new[] { new PointF(p[0].X, r.Bottom) }.Concat(p).Concat(new[] { new PointF(r.Right, r.Bottom) }).ToArray());
            using (var line = new Pen(color, S(2)) { LineJoin = LineJoin.Round }) g.DrawLines(line, p);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            const double GB = 1073741824.0;
            var g = e.Graphics;
            int load = (int)mem.Load, wide = W - 2 * Pad;
            var color = UiColor(load);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Fill(g, Card, S(Pad), S(HeroY), S(wide), S(ButtonsY - HeroY - 12), S(14));
            Fill(g, Card, S(Pad), S(AppsY), S(wide), S(SetY - AppsY - 12), S(14));
            Fill(g, Card, S(Pad), S(SetY), S(wide), S(LogY - SetY - 12), S(14));
            Fill(g, Card, S(Pad), S(LogY), S(wide), S(H - LogY - Pad), S(14));

            var ring = new Rectangle(S(In + 4), S(HeroY + 20), S(92), S(92));
            using (var track = new Pen(Raised, S(9))) g.DrawEllipse(track, ring);
            using (var arc = new Pen(color, S(9)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arc, ring, -90, 3.6f * load);
            TextRenderer.DrawText(g, load + "%", big, ring, Bright, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            const int X = In + 116;
            Write(g, load >= Red ? "Casi sin RAM" : load >= Warn ? "RAM alta" : "Todo bien", title, color, X, HeroY + 14, 206, TextFormatFlags.Left);
            Write(g, string.Format("{0:N1} de {1:N1} GB libres", mem.Avail / GB, mem.Total / GB), body, Bright, X, HeroY + 38, 206, TextFormatFlags.Left);
            Write(g, string.Format("{0:N1} GB reservados", (mem.TotalPage - mem.AvailPage) / GB), small, Soft, X, HeroY + 57, 206, TextFormatFlags.Left);
            DrawGraph(g, color, new Rectangle(S(X), S(HeroY + 84), S(W - In - X), S(34)));

            Write(g, "Lo que más RAM usa", head, Bright, In, AppsY + 9, 180, TextFormatFlags.Left);
            Write(g, "Clic para opciones", small, Soft, W - In - 140, AppsY + 9, 140, TextFormatFlags.Right);
            Write(g, "Últimas limpiezas", head, Bright, In, LogY + 9, 150, TextFormatFlags.Left);
            if (hotkey) Write(g, "Atajo: Ctrl+Alt+L", small, Soft, W - In - 150, LogY + 9, 150, TextFormatFlags.Right);
            if (history.Count == 0) Write(g, "Aún ninguna", small, Soft, In, LogY + 34, 200, TextFormatFlags.Left);
            for (int i = 0; i < history.Count; i++)
            {
                var h = history[i].Groups;
                int mb = int.Parse(h[8].Value), y = LogY + 33 + i * 22;
                bool today = h[1].Value + h[2].Value + h[3].Value == DateTime.Now.ToString("yyyyMMdd");
                Write(g, today ? h[4].Value : h[3].Value + "/" + h[2].Value, small, Soft, In, y, 44, TextFormatFlags.Left);
                Write(g, h[5].Value, small, Soft, In + 48, y, 70, TextFormatFlags.Left);
                Write(g, h[6].Value + "% → " + h[7].Value + "%", small, Bright, In + 124, y, 110, TextFormatFlags.Left);
                Write(g, mb >= 50 ? "+" + mb + " MB" : "sin mejora", small, mb >= 50 ? UiColor(0) : Soft, W - In - 90, y, 90, TextFormatFlags.Right);
            }
        }

        public void ShowStats(MemStatus m)
        {
            mem = m;
            history.Clear();
            try
            {
                var lines = File.Exists(LogFile) ? File.ReadAllLines(LogFile) : new string[0];
                for (int i = lines.Length - 1; i >= 0 && history.Count < 2; i--)
                {
                    var match = Line.Match(lines[i]);
                    if (match.Success) history.Add(match);
                }
            }
            catch (IOException) { }
            var top = TopApps(Rows);
            apps.BeginUpdate();
            while (apps.Items.Count < top.Count) apps.Items.Add(new ListViewItem());
            while (apps.Items.Count > top.Count) apps.Items.RemoveAt(top.Count);
            for (int i = 0; i < top.Count; i++)
            {
                apps.Items[i].Name = top[i].Name;
                apps.Items[i].Tag = top[i];
                apps.Items[i].Text = top[i].Name + ", " + Amount(top[i].Bytes);   // what a screen reader says
            }
            apps.EndUpdate();
            AccessibleDescription = m.Load + "% de RAM en uso";
            Invalidate();
        }

        public void Open()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            ShowStats(Mem());
        }

        public void Quit() { quitting = true; Close(); Application.Exit(); }

        // The X only hides the window: cleaning keeps working from the tray.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(3000, "RamAuto sigue activo", "Está junto al reloj. Haz clic en él para abrirlo.", ToolTipIcon.Info);
            }
            base.OnFormClosing(e);
        }
    }

    static void CleanAndTell(string why)
    {
        tray.ShowBalloonTip(3000, "RamAuto", "Recuperados " + Math.Max(0, Clean(why)) + " MB", ToolTipIcon.Info);
    }

    static string lastTrouble;

    // Unexpected failure: say it once and leave the details in error.txt for whoever has to fix it.
    static void Trouble(Exception e)
    {
        if (e.ToString() == lastTrouble) return;   // the timer would repeat it every second
        lastTrouble = e.ToString();
        string text = string.Format("RamAuto {0}, {1:yyyy-MM-dd HH:mm}\r\nWindows {2}, .NET {3}, administrador: {4}\r\n{5}\r\n",
            typeof(RamAuto).Assembly.GetName().Version.ToString(2), DateTime.Now, Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild", "?"), Environment.Version, IsAdmin, e), where = "";
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home != "") text = text.Replace(home, "(usuario)");
        foreach (var folder in new[] { Application.StartupPath, Path.GetTempPath() })
            try
            {
                string file = Path.Combine(folder, "error.txt");
                File.WriteAllText(file, text);
                where = "\n\nEl detalle está en:\n" + file + "\n\nMándaselo a quien te pasó la app para que lo arregle.";
                break;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        MessageBox.Show("Algo falló: " + e.Message + where, "RamAuto", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    static int SelfTest()
    {
        var now = DateTime.UtcNow;
        ReadSettings(new[] { "limite=200", "auto=0", "excluir=Spotify, ,obs", "basura" });
        lastUsed["word"] = now.AddMinutes(-5); lastUsed["excel"] = now.AddMinutes(-15);
        resting["chrome"] = now.AddMinutes(5); resting["edge"] = now.AddMinutes(-1);
        bool[] ok =
        {
            Red == 95, !autoOn, never.Count == 2,
            ShouldSkip("SPOTIFY", now, false), ShouldSkip("RobloxPlayerBeta", now, false), ShouldSkip("lsass", now, false), ShouldSkip("EasyAntiCheat_EOS", now, false),
            ShouldSkip("Word", now, false), !ShouldSkip("Excel", now, true),
            ShouldSkip("chrome", now, true), !ShouldSkip("chrome", now, false), !ShouldSkip("edge", now, true),
            ShouldSkip("FpsAuto", now, true), NextWait(3, 700) == 3, NextWait(3, 50) == 15, NextWait(15, 50) == 30, NextWait(60, 50) == 60, NextWait(60, 700) == 3,
            ExeIn("\"C:\\a b\\R.exe\" --tray") == "C:\\a b\\R.exe", ExeIn("C:\\R.exe") == "C:\\R.exe",
            CameBack(100, 80), !CameBack(100, 40),
            TopApps(5).Count == 5 && TopApps(5)[0].Bytes >= TopApps(5)[4].Bytes
        };
        return Array.IndexOf(ok, false) + 1;   // 0 = all good, otherwise the number of the failed check
    }

    // The user's own account may open it even when the running copy has admin rights.
    static EventWaitHandle OnlyOne(out bool first)
    {
        var who = new EventWaitHandleSecurity();
        who.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return new EventWaitHandle(false, EventResetMode.AutoReset, "RamAuto.Open", out first, who);
    }

    [STAThread]
    static int Main(string[] args)
    {
        string arg = args.Length > 0 ? args[0] : "";
        if (arg == "--test") return SelfTest();
        if (arg == "--deep") return Deep();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object o, ThreadExceptionEventArgs e) { Trouble(e.Exception); };
        AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs e) { Trouble((Exception)e.ExceptionObject); };
        try { if (File.Exists(SettingsFile)) ReadSettings(File.ReadAllLines(SettingsFile)); } catch (IOException) { }
        bool first;
        EventWaitHandle open;
        try
        {
            open = OnlyOne(out first);
            for (int i = 0; !first && arg == "--admin" && i < 50; i++) { open.Dispose(); Thread.Sleep(100); open = OnlyOne(out first); }   // the normal copy is closing
        }
        catch (UnauthorizedAccessException) { return 1; }   // already open under another account
        using (open)
        {
            if (!first) { open.Set(); return 0; }   // already running: show that window
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            string starts = StartupExe();
            if (starts != null && !File.Exists(starts)) StartsWithWindows = true;   // the folder was moved; another working copy is left alone
            tray = new NotifyIcon();
            win = new MainWindow();
            GC.KeepAlive(win.Handle);   // the shortcut needs the window handle even when starting hidden
            tray.ContextMenu = new ContextMenu(new[] {
                new MenuItem("Abrir", delegate { win.Open(); }),
                new MenuItem("Limpiar ahora", delegate { CleanAndTell("manual"); }),
                new MenuItem("Buscar actualizaciones (tienes la " + typeof(RamAuto).Assembly.GetName().Version.ToString(2) + ")", delegate { Process.Start(Updates); }),
                new MenuItem("-"),
                new MenuItem("Salir", delegate { tray.Visible = false; win.Quit(); }) });
            tray.MouseClick += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) win.Open(); };
            Tick();
            tray.Visible = true;
            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { if (open.WaitOne(0)) win.Open(); Tick(); };
            timer.Start();
            if (arg != "--tray") win.Open();
            Application.Run();
        }
        if (dropAdmin) Process.Start("explorer.exe", "\"" + Application.ExecutablePath + "\"").Dispose();   // Explorer opens it without admin rights
        return 0;
    }
}
