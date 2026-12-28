using System.Runtime.InteropServices;
using System.Text;

// Questions about other programs' windows, shared by Scaler, Counter and the main window.
static class Win
{
    public const int GlassStyle = 0x080800A8;   // no-activate, layered, tool window, click-through, topmost
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }

    // False for the desktop, the taskbar, the Start menu and our own windows.
    public static bool IsApp(IntPtr w)
    {
        if (w == IntPtr.Zero) return false;
        GetWindowThreadProcessId(w, out int pid);
        var kind = new StringBuilder(64);
        GetClassName(w, kind, 64);
        return pid != Environment.ProcessId && kind.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow" or "Windows.UI.Core.CoreWindow");
    }

    // The part of the window the program draws in, in screen pixels. False when there is nothing to see.
    public static bool ClientOnScreen(IntPtr w, out Rect r)
    {
        var p = new Point();
        bool ok = GetClientRect(w, out r) && ClientToScreen(w, ref p) && !IsIconic(w);
        r.L = p.X; r.T = p.Y; r.R += p.X; r.B += p.Y;
        return ok && r.R - r.L >= 64 && r.B - r.T >= 64;
    }

    public static int Refresh(Screen monitor)
    {
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(monitor.DeviceName, -1, ref mode) && mode.Frequency > 1 ? mode.Frequency : 60;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public short Spec, Driver, Size, Extra; public int Fields, X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YRes, TT, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public short LogPixels; public int Bits, Width, Height, DisplayFlags, Frequency, A, B, C, D, E, F, G, H;
    }
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool IsIconic(IntPtr w);
    [DllImport("user32")] public static extern bool ShowWindow(IntPtr w, int how);
    [DllImport("user32")] public static extern bool GetClientRect(IntPtr w, out Rect r);
    [DllImport("user32")] public static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr w, ref Point p);
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr w, out int pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder name, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DevMode d);
}
