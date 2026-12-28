using System.Runtime.InteropServices;
using TVCast.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Forms = System.Windows.Forms;

namespace WinCommon;

/// <summary>Pictures of one monitor, with the mouse pointer. Uses the graphics card's desktop
/// duplication and falls back to plain GDI copying where that isn't available.</summary>
public sealed class ScreenCapture : IFrameSource
{
    public int Width { get; }
    public int Height { get; }
    public string Method { get; private set; } = "";

    readonly string _device;
    readonly int _left, _top;
    readonly byte[] _desktop, _out;
    readonly Action<string> _log;
    readonly Lock _lock = new();
    bool _disposed;

    ID3D11Device? _d3d;
    ID3D11DeviceContext? _ctx;
    IDXGIOutputDuplication? _dup;
    ID3D11Texture2D? _staging;
    long _retryAt;
    int _dxFailures;

    nint _dc, _bmp, _bits, _oldBmp;

    public ScreenCapture(Action<string> log, string? deviceName = null)
    {
        _log = log;
        var s = Forms.Screen.AllScreens.FirstOrDefault(x => x.DeviceName == deviceName) ?? Forms.Screen.PrimaryScreen
            ?? throw new InvalidOperationException("No screen to capture");
        _device = s.DeviceName;
        // Physical pixels, whatever the display scaling is.
        var m = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (EnumDisplaySettings(_device, -1, ref m) && m.dmPelsWidth > 0) (_left, _top, Width, Height) = (m.dmPositionX, m.dmPositionY, (int)m.dmPelsWidth, (int)m.dmPelsHeight);
        else (_left, _top, Width, Height) = (s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height);
        _desktop = new byte[Width * Height * 4];
        _out = new byte[Width * Height * 4];

        nint screen = GetDC(0);
        _dc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = Width, biHeight = -Height, biPlanes = 1, biBitCount = 32 };
        _bmp = CreateDIBSection(_dc, ref bi, 0, out _bits, 0, 0);
        if (_bmp == 0) throw new InvalidOperationException("Not enough memory to capture the screen");
        _oldBmp = SelectObject(_dc, _bmp);

        if (!OpenDuplication()) Method = "GDI";
        log($"Screen {Width}x{Height} ({Method})");
    }

    bool OpenDuplication()
    {
        CloseDuplication();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
                using (adapter)
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                        using (output)
                        {
                            var d = output.Description;
                            if (d.DeviceName != _device) continue;
                            if (d.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified)) return false;
                            // The duplication has to come from the card that drives this monitor (laptops often have two).
                            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, [], out _d3d, out _ctx).CheckError();
                            using var o1 = output.QueryInterface<IDXGIOutput1>();
                            _dup = o1.DuplicateOutput(_d3d!);
                            var md = _dup.Description.ModeDescription;
                            if (md.Width != Width || md.Height != Height) { CloseDuplication(); return false; }
                            _staging = _d3d!.CreateTexture2D(new Texture2DDescription
                            {
                                Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                                BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
                            });
                            Method = "graphics card";
                            return true;
                        }
        }
        catch (Exception e) { _log($"graphics-card capture: {e.Message}"); CloseDuplication(); }
        return false;
    }

    void CloseDuplication()
    {
        _staging?.Dispose(); _staging = null;
        _dup?.Dispose(); _dup = null;
        _ctx?.Dispose(); _ctx = null;
        _d3d?.Dispose(); _d3d = null;
    }

    public byte[] Grab()
    {
        lock (_lock)
        {
            if (_disposed) return _out;
            if (_dup == null && Method != "GDI" && Environment.TickCount64 >= _retryAt)
            {
                // The desktop was switched away (lock screen, "Do you want to allow…", new resolution).
                _retryAt = Environment.TickCount64 + 500;
                if (!OpenDuplication() && ++_dxFailures > 20) { Method = "GDI"; _log("using plain screen copying"); }
            }
            if (_dup != null) FromDuplication(); else if (Method == "GDI") FromGdi();
            Buffer.BlockCopy(_desktop, 0, _out, 0, _out.Length);
            DrawPointer();
            return _out;
        }
    }

    unsafe void FromDuplication()
    {
        try
        {
            var r = _dup!.AcquireNextFrame(0, out var info, out var res);
            if (r == Vortice.DXGI.ResultCode.WaitTimeout) return;       // nothing changed
            r.CheckError();
            using (res)
            {
                if (info.LastPresentTime != 0)
                {
                    using var tex = res.QueryInterface<ID3D11Texture2D>();
                    _ctx!.CopyResource(_staging!, tex);
                    var map = _ctx.Map(_staging!, 0, MapMode.Read);
                    try
                    {
                        for (int y = 0; y < Height; y++)
                            Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, _desktop, y * Width * 4, Width * 4);
                    }
                    finally { _ctx.Unmap(_staging!, 0); }
                }
            }
            _dup.ReleaseFrame();
            _dxFailures = 0;
        }
        catch (SharpGen.Runtime.SharpGenException) { CloseDuplication(); }
    }

    void FromGdi()
    {
        nint screen = GetDC(0);
        BitBlt(_dc, 0, 0, Width, Height, screen, _left, _top, 0x00CC0020 | 0x40000000);
        ReleaseDC(0, screen);
        GdiFlush();
        Marshal.Copy(_bits, _desktop, 0, _desktop.Length);
        for (int i = 3; i < _desktop.Length; i += 4) _desktop[i] = 255;
    }

    unsafe void DrawPointer()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != 1 || ci.hCursor == 0) return;
        if (!GetIconInfo(ci.hCursor, out var ii)) return;
        if (ii.hbmMask != 0) DeleteObject(ii.hbmMask);
        if (ii.hbmColor != 0) DeleteObject(ii.hbmColor);
        int x = ci.x - _left - ii.xHotspot, y = ci.y - _top - ii.yHotspot;
        const int size = 128;       // big enough for enlarged pointers
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(Width, x + size), y1 = Math.Min(Height, y + size);
        if (x0 >= x1 || y0 >= y1) return;
        int row = (x1 - x0) * 4;
        // Windows draws the pointer itself (every kind: colour, masked, inverted) onto the
        // patch of picture under it, which is then copied back.
        for (int r = y0; r < y1; r++) Marshal.Copy(_out, (r * Width + x0) * 4, _bits + (r * Width + x0) * 4, row);
        DrawIconEx(_dc, x, y, ci.hCursor, 0, 0, 0, 0, 3);
        GdiFlush();
        for (int r = y0; r < y1; r++)
        {
            Marshal.Copy(_bits + (r * Width + x0) * 4, _out, (r * Width + x0) * 4, row);
            for (int i = (r * Width + x0) * 4 + 3, e = i + row; i < e; i += 4) _out[i] = 255;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseDuplication();
            SelectObject(_dc, _oldBmp); DeleteObject(_bmp); DeleteDC(_dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int cbSize, flags; public nint hCursor; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public int fIcon, xHotspot, yHotspot; public nint hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPels, biYPels, biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra; public uint dmFields;
        public int dmPositionX, dmPositionY; public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels; public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE m);
    [DllImport("user32")] static extern bool GetCursorInfo(ref CURSORINFO i);
    [DllImport("user32")] static extern bool GetIconInfo(nint icon, out ICONINFO i);
    [DllImport("user32")] static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
    [DllImport("user32")] static extern nint GetDC(nint w);
    [DllImport("user32")] static extern int ReleaseDC(nint w, nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER bi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32")] static extern bool DeleteObject(nint o);
    [DllImport("gdi32")] static extern bool BitBlt(nint d, int x, int y, int w, int h, nint s, int sx, int sy, uint op);
    [DllImport("gdi32")] static extern bool GdiFlush();
}
