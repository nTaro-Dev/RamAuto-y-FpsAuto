using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

// The pictures of one window, handed over by Windows the way a recorder gets them. Nothing is injected into the game.
sealed class WindowCapture : IDisposable
{
    readonly IDirect3DDevice device;
    readonly Direct3D11CaptureFramePool pool;
    readonly GraphicsCaptureSession session;
    public SizeInt32 Size { get; private set; }

    // arrived runs on another thread. Pass a small size when the picture itself does not matter.
    public WindowCapture(ID3D11Device d3d, IntPtr window, Action<WindowCapture> arrived, SizeInt32? size = null)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("Este Windows no permite capturar ventanas. Hace falta Windows 10 versión 2004 o posterior, sin la captura de pantalla desactivada.");
        using (var dxgi = d3d.QueryInterface<IDXGIDevice>())
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var p));
            device = MarshalInterface<IDirect3DDevice>.FromAbi(p);
            Marshal.Release(p);
        }
        try
        {
            var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            var abi = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>().CreateForWindow(window, ref iid);
            var item = GraphicsCaptureItem.FromAbi(abi);
            Marshal.Release(abi);
            Size = size ?? item.Size;
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, Size);
            pool.FrameArrived += (_, _) => arrived(this);
            session = pool.CreateCaptureSession(item);
            // Each of these is missing in some Windows version, and only makes things nicer.
            Try("IsBorderRequired", () => session.IsBorderRequired = false);
            Try("MinUpdateInterval", () => session.MinUpdateInterval = TimeSpan.FromMilliseconds(1));   // otherwise Windows stops at 60 FPS
            Try("IsCursorCaptureEnabled", () => session.IsCursorCaptureEnabled = false);                // Scaler draws the pointer itself
            session.StartCapture();
        }
        catch { Dispose(); throw; }
    }

    static void Try(string property, Action set)
    {
        try { if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", property)) set(); }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidCastException) { }
    }

    public Direct3D11CaptureFrame Next() => pool.TryGetNextFrame();

    public void Resize(SizeInt32 size)
    {
        Size = size;
        if (size.Width > 0 && size.Height > 0) pool.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, size);
    }

    public static ID3D11Texture2D Texture(Direct3D11CaptureFrame frame)
    {
        var iid = typeof(ID3D11Texture2D).GUID;
        using var surface = frame.Surface;
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        try { return new ID3D11Texture2D(access.GetInterface(ref iid)); }
        finally { Marshal.ReleaseComObject(access); }   // dozens per second: too many to leave to the garbage collector
    }

    public void Dispose() { session?.Dispose(); pool?.Dispose(); device?.Dispose(); }

    [ComImport, System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop { IntPtr CreateForWindow(IntPtr window, ref Guid iid); }
    [ComImport, System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { IntPtr GetInterface(ref Guid iid); }
    [DllImport("d3d11")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, out IntPtr device);
}
