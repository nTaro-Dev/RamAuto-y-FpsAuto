// Turns a failure into something a person can act on, and leaves the details in error.txt for whoever has to fix it.
static class Trouble
{
    public static string Explain(Exception e) => (uint)e.HResult switch
    {
        0x887A0004 => "La gráfica o su controlador no son compatibles con DirectX 11. Actualiza el controlador de la gráfica.",
        0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020 => "El controlador de la gráfica se reinició. Vuelve a empezar y, si se repite, actualízalo.",
        0x80070005 => "Windows no dio permiso para capturar esa ventana.",
        0x80070057 when e is ArgumentException => "Esa ventana no se puede capturar.",
        0x8007000E => "No queda memoria suficiente.",
        _ when e is NotSupportedException => e.Message,
        _ => "Algo falló: " + e.Message
    };

    // Returns where the details were left, or null.
    public static string Save(Exception e)
    {
        string gpus = "";
        try
        {
            using var f = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            for (uint i = 0; f.EnumAdapters1(i, out var a).Success; i++) using (a) gpus += $"  {i}: {a.Description1.Description}, {(ulong)a.Description1.DedicatedVideoMemory >> 20} MB\r\n";
        }
        catch (Exception x) { gpus = "  no se pudo leer: " + x.Message + "\r\n"; }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string text = $"FpsAuto {typeof(Trouble).Assembly.GetName().Version.ToString(2)}, {DateTime.Now:yyyy-MM-dd HH:mm}\r\nWindows {Environment.OSVersion.Version}\r\nGráficas:\r\n{gpus}Error 0x{e.HResult:X8}\r\n{e}\r\n";
        if (home != "") text = text.Replace(home, "(usuario)", StringComparison.OrdinalIgnoreCase);
        foreach (var folder in new[] { AppContext.BaseDirectory, Path.GetTempPath() })
            try { string file = Path.Combine(folder, "error.txt"); File.WriteAllText(file, text); return file; }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return null;
    }

    static string last;

    public static void Tell(Exception e)
    {
        if (e.ToString() == last) return;   // a timer failing over and over must not open a window each time
        last = e.ToString();
        string file = Save(e);
        MessageBox.Show(Explain(e) + (file == null ? "" : "\n\nEl detalle está en:\n" + file + "\n\nMándaselo a quien te pasó la app para que lo arregle."), "FpsAuto", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
