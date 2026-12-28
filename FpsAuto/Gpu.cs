using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

// The image pipeline: real frames in, scaled and in-between frames out. Knows nothing about windows.
sealed class Gpu : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Consts { public float SrcW, SrcH, DstW, DstH, T, Sharp; public uint Level, Top; public float HudW, HudH; public uint Fine, Pad; public float CurX, CurY, CurW, CurH; }

    // One texture with every view it needs.
    public sealed class Tex : IDisposable
    {
        public ID3D11Texture2D T; public ID3D11ShaderResourceView Srv; public ID3D11UnorderedAccessView Uav; public ID3D11RenderTargetView Rtv;
        public int W, H;
        public Tex(ID3D11Device d, int w, int h, Format f, bool compute = false, int mips = 1)
        {
            W = w; H = h;
            var bind = BindFlags.ShaderResource | BindFlags.RenderTarget | (compute ? BindFlags.UnorderedAccess : 0);
            T = d.CreateTexture2D(new Texture2DDescription(f, (uint)w, (uint)h, 1, (uint)mips, bind, miscFlags: mips > 1 ? ResourceOptionFlags.GenerateMips : 0));
            Srv = d.CreateShaderResourceView(T);
            Rtv = d.CreateRenderTargetView(T);
            if (compute) Uav = d.CreateUnorderedAccessView(T);
        }
        public void Dispose() { Srv.Dispose(); Uav?.Dispose(); Rtv.Dispose(); T.Dispose(); }
    }

    const int Top = 4;                                       // coarsest motion level: 1/16 of the size, reaches about 128 px per frame
    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Ctx;
    public readonly string Name;
    readonly ID3D11ComputeShader luma, flowCs, interp;
    readonly ID3D11PixelShader scale, final;
    readonly ID3D11VertexShader vs;
    readonly ID3D11Buffer cb;
    readonly ID3D11SamplerState linear;
    Tex prev, cur, prevLuma, curLuma, mid, scaled, hud, pointer;
    readonly Tex[] flow = new Tex[Top + 1];
    public bool Light;                                       // weak GPU: motion in 16 px cells instead of 8
    Consts k;

    public Gpu(int adapterIndex = 0)
    {
        (Device, Ctx, Name) = NewDevice(adapterIndex, FeatureLevel.Level_11_0);
        using (var mt = Device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);   // the capture API uses the device from its own thread
        using var stream = typeof(Gpu).Assembly.GetManifestResourceStream("shaders.hlsl");
        string code = new StreamReader(stream).ReadToEnd();
        ReadOnlySpan<byte> C(string entry, string profile) => Compiler.Compile(code, entry, "shaders.hlsl", profile).Span;
        luma = Device.CreateComputeShader(C("CSLuma", "cs_5_0"));
        flowCs = Device.CreateComputeShader(C("CSFlow", "cs_5_0"));
        interp = Device.CreateComputeShader(C("CSInterp", "cs_5_0"));
        vs = Device.CreateVertexShader(C("VSMain", "vs_5_0"));
        scale = Device.CreatePixelShader(C("PSScale", "ps_5_0"));
        final = Device.CreatePixelShader(C("PSFinal", "ps_5_0"));
        cb = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Consts>(), BindFlags.ConstantBuffer));
        linear = Device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
    }

    // The first graphics card, from the given one on, that can do it: the main one may be too old or a virtual display.
    public static (ID3D11Device Device, ID3D11DeviceContext Ctx, string Name) NewDevice(int from, params FeatureLevel[] levels)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = (uint)from; factory.EnumAdapters1(i, out var adapter).Success; i++)
            using (adapter)
                if (D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels, out ID3D11Device device, out ID3D11DeviceContext ctx).Success)
                    return (device, ctx, adapter.Description1.Description);
        throw new NotSupportedException("Ninguna gráfica de esta PC es compatible con DirectX 11, que FpsAuto necesita. Actualiza el controlador de la gráfica.");
    }

    public Tex Current => cur;
    public Tex Middle => mid;

    // True when the size changed, so there is no earlier frame to work with.
    public bool SetSource(int w, int h)
    {
        if (cur != null && cur.W == w && cur.H == h) return false;
        DropSource();
        prev = new Tex(Device, w, h, Format.B8G8R8A8_UNorm); cur = new Tex(Device, w, h, Format.B8G8R8A8_UNorm);
        prevLuma = new Tex(Device, w, h, Format.R8_UNorm, true, Top + 1); curLuma = new Tex(Device, w, h, Format.R8_UNorm, true, Top + 1);
        mid = new Tex(Device, w, h, Format.R8G8B8A8_UNorm, true);
        for (int l = 0; l <= Top; l++) flow[l] = new Tex(Device, Cells(w, l), Cells(h, l), Format.R16G16_Float, true);
        k.SrcW = w; k.SrcH = h;
        return true;
    }
    static int Cells(int px, int level) => (px + (8 << level) - 1) / (8 << level);

    // Call before writing the newest frame into Current.
    public void NextFrame() { (prev, cur) = (cur, prev); (prevLuma, curLuma) = (curLuma, prevLuma); }

    // Call after writing it, if in-between frames are wanted.
    public void Analyze()
    {
        Push();
        Ctx.CSSetShaderResource(1, cur.Srv);
        Run(luma, curLuma, 8);
        Ctx.GenerateMips(curLuma.Srv);
    }

    // Draws into Middle the frame at t (0 = previous real frame, 1 = newest).
    public void MakeMiddle(float t)
    {
        int fine = Light ? 1 : 0;
        k.T = t; k.Top = Top; k.Fine = (uint)fine;
        Ctx.CSSetSampler(0, linear);
        Ctx.CSSetShaderResource(2, prevLuma.Srv);
        Ctx.CSSetShaderResource(3, curLuma.Srv);
        for (int l = Top; l >= fine; l--)
        {
            k.Level = (uint)l; Push();
            Ctx.CSSetShaderResource(4, l == Top ? null : flow[l + 1].Srv);
            Run(flowCs, flow[l], 4);
        }
        Ctx.CSSetShaderResource(0, prev.Srv);
        Ctx.CSSetShaderResource(1, cur.Srv);
        Ctx.CSSetShaderResource(4, flow[fine].Srv);
        Run(interp, mid, 8);
        for (uint s = 0; s < 5; s++) Ctx.CSSetShaderResource(s, null);
    }

    // Scales image to w x h and draws it centred on target.
    public void Draw(Tex image, ID3D11RenderTargetView target, int targetW, int targetH, int w, int h, float sharp)
    {
        if (scaled == null || scaled.W != w || scaled.H != h) { scaled?.Dispose(); scaled = new Tex(Device, w, h, Format.R8G8B8A8_UNorm); }
        k.DstW = w; k.DstH = h; k.Sharp = sharp; k.HudW = hud?.W ?? 0; k.HudH = hud?.H ?? 0;
        k.CurX = PointerAt.X; k.CurY = PointerAt.Y; k.CurW = pointer?.W ?? 0; k.CurH = pointer?.H ?? 0;
        Push();
        Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Ctx.VSSetShader(vs);
        Pass(scale, image, scaled.Rtv, 0, 0, w, h);
        Ctx.ClearRenderTargetView(target, new Vortice.Mathematics.Color4(0, 0, 0, 1));
        Ctx.PSSetShaderResource(5, hud?.Srv);
        Ctx.PSSetShaderResource(6, pointer?.Srv);
        Pass(final, scaled, target, (targetW - w) / 2, (targetH - h) / 2, w, h);
    }

    void Pass(ID3D11PixelShader ps, Tex from, ID3D11RenderTargetView to, int x, int y, int w, int h)
    {
        Ctx.OMSetRenderTargets(to);
        Ctx.RSSetViewport(x, y, w, h);
        Ctx.PSSetShader(ps);
        Ctx.PSSetConstantBuffer(0, cb);
        Ctx.PSSetShaderResource(0, from.Srv);
        Ctx.Draw(3, 0);
        Ctx.PSSetShaderResource(0, null);
        Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null);
    }

    void Run(ID3D11ComputeShader cs, Tex output, int group)
    {
        Ctx.CSSetShader(cs);
        Ctx.CSSetConstantBuffer(0, cb);
        Ctx.CSSetUnorderedAccessView(0, output.Uav);
        Ctx.Dispatch((uint)((output.W + group - 1) / group), (uint)((output.H + group - 1) / group), 1);
        Ctx.CSSetUnorderedAccessView(0, null);
    }

    void Push() => Ctx.UpdateSubresource(in k, cb);

    public Point PointerAt;                                  // in pixels of the scaled picture
    public void SetHud(Bitmap bmp) => Replace(ref hud, bmp);
    public void SetPointer(Bitmap bmp) => Replace(ref pointer, bmp);

    void Replace(ref Tex t, Bitmap bmp)
    {
        if (bmp == null) { t?.Dispose(); t = null; return; }
        if (t == null || t.W != bmp.Width || t.H != bmp.Height) { t?.Dispose(); t = new Tex(Device, bmp.Width, bmp.Height, Format.B8G8R8A8_UNorm); }
        Upload(t, bmp);
    }

    public void Upload(Tex to, Bitmap bmp)
    {
        var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        Ctx.UpdateSubresource(to.T, 0, null, d.Scan0, (uint)d.Stride, 0);
        bmp.UnlockBits(d);
    }

    // Reads a texture back as bytes, 4 per pixel. For the self-test; also waits for the GPU.
    public byte[] Read(Tex t)
    {
        var desc = t.T.Description;
        desc.Usage = ResourceUsage.Staging; desc.BindFlags = 0; desc.CPUAccessFlags = CpuAccessFlags.Read; desc.MiscFlags = 0;
        using var copy = Device.CreateTexture2D(desc);
        Ctx.CopyResource(copy, t.T);
        var map = Ctx.Map(copy, 0, MapMode.Read);
        var data = new byte[t.W * t.H * 4];
        for (int y = 0; y < t.H; y++) Marshal.Copy(map.DataPointer + y * (int)map.RowPitch, data, y * t.W * 4, t.W * 4);
        Ctx.Unmap(copy, 0);
        return data;
    }

    void DropSource()
    {
        foreach (var t in new[] { prev, cur, prevLuma, curLuma, mid }.Concat(flow)) t?.Dispose();
    }

    public void Dispose()
    {
        DropSource(); scaled?.Dispose(); hud?.Dispose(); pointer?.Dispose();
        foreach (var d in new IDisposable[] { luma, flowCs, interp, scale, final, vs, cb, linear, Ctx, Device }) d.Dispose();
    }
}
