using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

// FpsAuto.exe --test [gpu number] [folder for pictures]: draws a fake game where the right answer is known, and measures how close we get.
static class SelfTest
{
    // t is time in frames. Background, a box and a ball all move differently; the HUD stays still.
    static Bitmap Scene(int w, int h, float t)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.ScaleTransform(w / 1280f, h / 720f);
        g.Clear(Color.FromArgb(90, 130, 170));
        var rnd = new Random(7);
        for (int i = 0; i < 900; i++)
        {
            float x = rnd.Next(-100, 1500) + 12 * t, y = rnd.Next(-50, 760) + 4 * t, s = rnd.Next(8, 70);
            using var b = new SolidBrush(Color.FromArgb(rnd.Next(40, 220), rnd.Next(40, 220), rnd.Next(40, 220)));
            if (i % 3 == 0) g.FillEllipse(b, x, y, s, s); else g.FillPolygon(b, new[] { new PointF(x, y), new PointF(x + s, y + s / 3), new PointF(x + s / 4, y + s) });
        }
        using var font = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel);
        float bx = 500 - 30 * t, by = 260 + 10 * t;
        using (var hatch = new HatchBrush(HatchStyle.LargeConfetti, Color.White, Color.DarkRed)) { g.RenderingOrigin = Point.Empty; g.FillRectangle(Brushes.DarkRed, bx, by, 180, 180); }
        for (int i = 0; i < 6; i++) g.FillRectangle(Brushes.Gold, bx + 10 + i * 28, by + 15 + i * 20, 20, 14);
        g.FillEllipse(Brushes.MediumSeaGreen, 850 + 8 * t, 150 + 44 * t, 90, 90);
        g.FillEllipse(Brushes.White, 875 + 8 * t, 170 + 44 * t, 20, 20);
        g.DrawString("Vida 100   Nivel 27", font, Brushes.White, 30, 660);
        g.DrawRectangle(Pens.White, 1100, 30, 150, 150);
        return bmp;
    }

    static byte[] Bytes(Bitmap b)
    {
        var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var a = new byte[b.Width * b.Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(d.Scan0, a, 0, a.Length);
        b.UnlockBits(d);
        return a;
    }

    // Our render textures are RGBA, bitmaps are BGRA.
    static byte[] Swap(byte[] a) { for (int i = 0; i < a.Length; i += 4) (a[i], a[i + 2]) = (a[i + 2], a[i]); return a; }

    // Likeness in dB, higher is better; +6 dB means half the error.
    static double Psnr(byte[] a, byte[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i += 4) for (int c = 0; c < 3; c++) { double d = a[i + c] - b[i + c]; sum += d * d; }
        return 10 * Math.Log10(255 * 255 / (sum / (a.Length / 4 * 3) + 1e-9));
    }

    static void Save(byte[] a, int w, int h, string file)
    {
        using var b = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        System.Runtime.InteropServices.Marshal.Copy(a, 0, d.Scan0, a.Length);
        b.UnlockBits(d); b.Save(file);
    }

    static byte[] Resize(Bitmap b, int w, int h, InterpolationMode m)
    {
        using var r = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(r))
        using (var edge = new ImageAttributes())
        {
            edge.SetWrapMode(WrapMode.TileFlipXY);
            g.InterpolationMode = m; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(b, new Rectangle(0, 0, w, h), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, edge);
        }
        return Bytes(r);
    }

    public static int Run(string[] args)
    {
        var o = new StringBuilder();
        int bad = 0;
        void Check(string what, bool ok) { o.AppendLine((ok ? "BIEN  " : "FALLA ") + what); if (!ok) bad++; }
        Check("contador", Counter.Label(60, 165) == "60 FPS" && Counter.Label(165, 165) == "165+ FPS" && Counter.Label(0, 60) == "0 FPS"
            && Counter.Rate(Enumerable.Range(0, 59).Select(i => i * 1000 / 60.0).ToArray()) == 60 && Counter.Rate([]) == 0 && Counter.Rate([5, 15]) == 2);
        Check("explicar errores", Trouble.Explain(new NotSupportedException("x")) == "x" && Trouble.Explain(new COMException("", unchecked((int)0x887A0005))).Contains("controlador"));
        const int w = 1280, h = 720;
        using var gpu = new Gpu(args.Length > 1 ? int.Parse(args[1]) : 0);
        o.AppendLine("GPU: " + gpu.Name);
        using Bitmap f0 = Scene(w, h, 0), f1 = Scene(w, h, 1), third = Scene(w, h, 1 / 3f), half = Scene(w, h, 0.5f);
        gpu.SetSource(w, h);
        gpu.Upload(gpu.Current, f0); gpu.Analyze();
        gpu.NextFrame();
        gpu.Upload(gpu.Current, f1); gpu.Analyze();

        byte[] a = Bytes(f0), b = Bytes(f1), mix = new byte[a.Length], truth = Bytes(half);
        for (int i = 0; i < a.Length; i++) mix[i] = (byte)((a[i] + b[i]) / 2);
        gpu.MakeMiddle(0.5f);
        var made = Swap(gpu.Read(gpu.Middle));
        double ours = Psnr(made, truth), blend = Psnr(mix, truth), repeat = Psnr(a, truth);
        Check($"fotograma generado {ours:F1} dB (mezclar {blend:F1}, repetir {repeat:F1})", ours > blend + 5);
        gpu.Light = true;
        gpu.MakeMiddle(0.5f);
        double light = Psnr(Swap(gpu.Read(gpu.Middle)), truth);
        Check($"fotograma generado en modo ligero {light:F1} dB", light > blend + 5);
        gpu.Light = false;
        gpu.MakeMiddle(1 / 3f);
        double t3 = Psnr(Swap(gpu.Read(gpu.Middle)), Bytes(third));
        Check($"fotograma a 1/3 {t3:F1} dB", t3 > blend + 4);

        using var big = Scene(1920, 1080, 0);
        using var target = new Gpu.Tex(gpu.Device, 1920, 1080, Vortice.DXGI.Format.R8G8B8A8_UNorm);
        using var low = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(low)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(big, 0, 0, w, h); }
        gpu.Upload(gpu.Current, low);
        gpu.Draw(gpu.Current, target.Rtv, 1920, 1080, 1920, 1080, 0);
        var up = Swap(gpu.Read(target));
        gpu.Draw(gpu.Current, target.Rtv, 1920, 1080, 1920, 1080, 0.5f);
        var sharp = Swap(gpu.Read(target));
        var full = Bytes(big);
        double pu = Psnr(up, full), ps = Psnr(sharp, full), pl = Psnr(Resize(low, 1920, 1080, InterpolationMode.HighQualityBilinear), full);
        Check($"escalado 720p a 1080p {pu:F1} dB, con nitidez {ps:F1} (bilineal {pl:F1})", pu > pl);

        double Time(Action work)
        {
            gpu.Read(target);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 60; i++) work();
            gpu.Read(target);
            return sw.Elapsed.TotalMilliseconds / 60;
        }
        o.AppendLine($"coste: escalar {Time(() => gpu.Draw(gpu.Current, target.Rtv, 1920, 1080, 1920, 1080, 0.5f)):F2} ms, generar un fotograma {Time(() => { gpu.Analyze(); gpu.MakeMiddle(0.5f); }):F2} ms");
        gpu.Light = true;
        o.AppendLine($"coste en modo ligero: generar un fotograma {Time(() => { gpu.Analyze(); gpu.MakeMiddle(0.5f); }):F2} ms");
        if (args.Length > 2)
        {
            Save(made, w, h, Path.Combine(args[2], "generado.png")); Save(truth, w, h, Path.Combine(args[2], "real.png"));
            Save(sharp, 1920, 1080, Path.Combine(args[2], "escalado.png"));
        }
        Console.Write(o);
        return bad;
    }
}
