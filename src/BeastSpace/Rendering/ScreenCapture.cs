using System.Diagnostics;
using System.Runtime.InteropServices;
using BeastSpace.Platform;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace BeastSpace.Rendering;

/// <summary>Живая текстура экрана. Все методы вызываются из потока рендера.</summary>
public abstract class ScreenCapture : IDisposable
{
    protected readonly ID3D11Device Device;
    protected ID3D11Texture2D? Output;
    public ID3D11ShaderResourceView? View { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public long Frames { get; protected set; }
    public abstract string Kind { get; }
    private bool _mipsReady;

    protected ScreenCapture(ID3D11Device device) => Device = device;

    /// <summary>Забирает свежий кадр, если он есть. Не ждёт.</summary>
    public abstract void Update(ID3D11DeviceContext context);

    /// <summary>Уменьшенные копии нужны только сильно уменьшенным экранам, а стоят дороже самого захвата.</summary>
    public void EnsureMips(ID3D11DeviceContext context)
    {
        if (_mipsReady || View is null) return;
        context.GenerateMips(View);
        _mipsReady = true;
    }

    protected void Refreshed() { _mipsReady = false; Frames++; }

    protected void EnsureOutput(int width, int height)
    {
        if (Output is not null && Width == width && Height == height) return;
        ReleaseOutput();
        Width = width;
        Height = height;
        Output = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 0,
            BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags: ResourceOptionFlags.GenerateMips));
        View = Device.CreateShaderResourceView(Output);
    }

    protected virtual void ReleaseOutput()
    {
        View?.Dispose();
        View = null;
        Output?.Dispose();
        Output = null;
    }

    public virtual void Dispose() => ReleaseOutput();

    /// <summary>Всегда использовать Windows Graphics Capture (для ноутбуков, где быстрый захват сбоит).</summary>
    public static bool Compatible { get; set; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Noted = new();
    /// <summary>Повторы той же причины в журнал не идут.</summary>
    private static void Note(string device, string text)
    {
        if (!Noted.TryGetValue(device, out string? last) || last != text) Log.Warn($"{device}: {text}");
        Noted[device] = text;
    }

    /// <summary>Быстрый захват на той же видеокарте; если он недоступен — Windows Graphics Capture.</summary>
    public static ScreenCapture OpenDisplay(ID3D11Device device, CursorPainter painter, IDXGIAdapter1 renderAdapter, string deviceName)
    {
        if (Compatible) return GraphicsCapture.ForMonitor(device, deviceName);
        try
        {
            for (uint i = 0; renderAdapter.EnumOutputs(i, out IDXGIOutput? output).Success; i++)
            {
                using (output)
                {
                    if (output!.Description.DeviceName != deviceName) continue;
                    return new DuplicationCapture(device, painter, output);
                }
            }
            Note(deviceName, $"на другой видеокарте ({RenderEngine.DescribeOutputs()}), использую Windows Graphics Capture.");
        }
        catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or NotSupportedException)
        {
            Note(deviceName, $"быстрый захват недоступен ({e.Message.Trim()}), использую Windows Graphics Capture.");
        }
        return GraphicsCapture.ForMonitor(device, deviceName);
    }
}

/// <summary>Неподвижная картинка: подсказки поверх экранов.</summary>
public sealed unsafe class StillImage : ScreenCapture
{
    public override string Kind => "картинка";

    public StillImage(ID3D11Device device, ID3D11DeviceContext context, FrameImage image) : base(device)
    {
        EnsureOutput(image.Width, image.Height);
        fixed (byte* p = image.Pixels) context.UpdateSubresource(Output!, 0, null, (nint)p, (uint)image.Width * 4, 0);
        Refreshed();
    }

    public override void Update(ID3D11DeviceContext context) { }
}

/// <summary>DXGI Desktop Duplication: минимальная задержка, курсор рисуется отдельно.</summary>
public sealed class DuplicationCapture : ScreenCapture
{
    private static long _reported;
    private readonly CursorPainter _painter;
    private readonly IDXGIOutput5 _output;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _desktop;
    private ID3D11RenderTargetView? _target;
    private readonly CursorShape _cursor;
    private int _cursorX, _cursorY;
    private bool _cursorVisible;
    private long _retryAt, _copiedAt, _lostAt;

    public override string Kind => "DXGI";

    public DuplicationCapture(ID3D11Device device, CursorPainter painter, IDXGIOutput output) : base(device)
    {
        _painter = painter;
        _cursor = new CursorShape(device);
        _output = output.QueryInterface<IDXGIOutput5>();
        try { Open(); }
        catch { Dispose(); throw; }
    }

    private void Open()
    {
        _duplication = _output.DuplicateOutput1(Device, [Format.B8G8R8A8_UNorm]);
        var d = _duplication.Description;
        if (d.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified)) throw new NotSupportedException("экран повёрнут");
    }

    public override void Update(ID3D11DeviceContext context)
    {
        if (_duplication is null)
        {
            if (Stopwatch.GetTimestamp() < _retryAt) return;
            try { Open(); }
            catch (SharpGen.Runtime.SharpGenException)
            {
                // Обычно захват возвращается через кадр-другой: первую секунду пробуем часто, чтобы экран не замирал.
                _retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / (Stopwatch.GetElapsedTime(_lostAt).TotalSeconds < 1 ? 50 : 4);
                return;
            }
        }
        var result = _duplication!.AcquireNextFrame(0, out var info, out IDXGIResource? resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout) return;
        if (result.Failure)
        {
            // При перестройке мониторов это повторяется сотнями и вытесняет из отчёта всё полезное.
            if (Stopwatch.GetElapsedTime(_reported).TotalSeconds > 10)
            {
                _reported = Stopwatch.GetTimestamp();
                Log.Info($"Захват экрана сбросился ({result.Code:X8}), открываю заново.");
            }
            // Смена режима, UAC или полноэкранная игра: захват надо открыть заново.
            _duplication.Dispose();
            _duplication = null;
            _retryAt = _lostAt = Stopwatch.GetTimestamp();
            return;
        }
        bool changed = false;
        using (resource)
        {
            // Windows шлёт кадры и тогда, когда на экране ничего не поменялось. Раз в четверть секунды копируем в любом случае.
            long now = Stopwatch.GetTimestamp();
            if (_desktop is null || info.LastPresentTime != 0 && (info.TotalMetadataBufferSize > 0 || now - _copiedAt > Stopwatch.Frequency / 4))
            {
                _copiedAt = now;
                using var frame = resource!.QueryInterface<ID3D11Texture2D>();
                var d = frame.Description;
                if (_desktop is null || Width != d.Width || Height != d.Height)
                {
                    EnsureOutput((int)d.Width, (int)d.Height);
                    _desktop = Device.CreateTexture2D(new Texture2DDescription(d.Format, d.Width, d.Height, 1, 1, BindFlags.ShaderResource));
                    _target = Device.CreateRenderTargetView(Output!, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, d.Format, 0));
                }
                context.CopyResource(_desktop, frame);
                changed = true;
            }
            if (info.LastMouseUpdateTime != 0)
            {
                _cursorVisible = info.PointerPosition.Visible;
                _cursorX = info.PointerPosition.Position.X;
                _cursorY = info.PointerPosition.Position.Y;
                changed = true;
            }
            if (info.PointerShapeBufferSize > 0) { ReadShape(info.PointerShapeBufferSize); changed = true; }
        }
        _duplication.ReleaseFrame();
        if (!changed || _desktop is null) return;
        context.CopySubresourceRegion(Output!, 0, 0, 0, 0, _desktop, 0);
        if (_cursorVisible) _painter.Draw(context, _target!, Width, Height, _cursor, _cursorX, _cursorY);
        Refreshed();
    }

    private unsafe void ReadShape(uint size)
    {
        var data = new byte[size];
        fixed (byte* p = data)
        {
            if (_duplication!.GetFramePointerShape(size, (nint)p, out _, out OutduplPointerShapeInfo info).Failure) return;
            _cursor.Load(data, (int)info.Type, (int)info.Width, (int)info.Height, (int)info.Pitch);
        }
    }

    protected override void ReleaseOutput()
    {
        _target?.Dispose();
        _target = null;
        _desktop?.Dispose();
        _desktop = null;
        base.ReleaseOutput();
    }

    public override void Dispose()
    {
        _duplication?.Dispose();
        _output.Dispose();
        _cursor.Dispose();
        base.Dispose();
    }
}

/// <summary>Windows Graphics Capture: окна приложений, повёрнутые экраны и экраны другой видеокарты.</summary>
public sealed unsafe class GraphicsCapture : ScreenCapture
{
    private readonly GraphicsCaptureItem _item;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private Windows.Graphics.SizeInt32 _size;

    public override string Kind => "WGC";
    public bool Closed { get; private set; }

    public static GraphicsCapture ForMonitor(ID3D11Device device, string deviceName)
    {
        nint found = 0;
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = (uint)sizeof(MONITORINFOEX) };
            if (GetMonitorInfoW(monitor, &info) && new string(info.szDevice) == deviceName) { found = monitor; return false; }
            return true;
        }, 0);
        if (found == 0) throw new InvalidOperationException($"Монитор {deviceName} не найден.");
        return new GraphicsCapture(device, found, true);
    }

    public static GraphicsCapture ForWindow(ID3D11Device device, nint window) => new(device, window, false);

    private GraphicsCapture(ID3D11Device device, nint handle, bool monitor) : base(device)
    {
        _item = CreateItem(handle, monitor);
        _item.Closed += (_, _) => Closed = true;
        _size = _item.Size;
        using (var dxgi = device.QueryInterface<IDXGIDevice>())
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint p));
            try { _winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(p); }
            finally { Marshal.Release(p); }
        }
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
        _session = _pool.CreateCaptureSession(_item);
        if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            TryHideBorder(_session);
        _session.StartCapture();
    }

    private static void TryHideBorder(GraphicsCaptureSession session)
    {
        try { session.GetType().GetProperty("IsBorderRequired")?.SetValue(session, false); }
        catch (System.Reflection.TargetInvocationException) { }
    }

    public override void Update(ID3D11DeviceContext context)
    {
        Direct3D11CaptureFrame? last = null;
        while (_pool.TryGetNextFrame() is { } next) { last?.Dispose(); last = next; }
        if (last is null) return;
        using (last)
        {
            var size = last.ContentSize;
            if (size.Width < 1 || size.Height < 1) return;
            using (var texture = GetTexture(last.Surface))
            {
                var d = texture.Description;
                EnsureOutput(size.Width, size.Height);
                context.CopySubresourceRegion(Output!, 0, 0, 0, 0, texture, 0,
                    new Box(0, 0, 0, (int)Math.Min(d.Width, (uint)size.Width), (int)Math.Min(d.Height, (uint)size.Height), 1));
            }
            Refreshed();
            if (size.Width == _size.Width && size.Height == _size.Height) return;
            _size = size;
        }
        _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
    }

    private static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        nint unknown = ((WinRT.IWinRTObject)surface).NativeObject.ThisPtr;
        var access = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in access, out nint p));
        try
        {
            var iid = typeof(ID3D11Texture2D).GUID;
            nint texture;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, Guid*, nint*, int>)(*(void***)p)[3])(p, &iid, &texture));
            return new ID3D11Texture2D(texture);
        }
        finally { Marshal.Release(p); }
    }

    private static GraphicsCaptureItem CreateItem(nint handle, bool monitor)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out nint hstring));
        var interop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        nint factory = 0, item = 0;
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstring, ref interop, out factory));
            var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            var create = (delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(void***)factory)[monitor ? 4 : 3];
            Marshal.ThrowExceptionForHR(create(factory, handle, &iid, &item));
            return GraphicsCaptureItem.FromAbi(item);
        }
        finally
        {
            if (item != 0) Marshal.Release(item);
            if (factory != 0) Marshal.Release(factory);
            WindowsDeleteString(hstring);
        }
    }

    public override void Dispose()
    {
        _session.Dispose();
        _pool.Dispose();
        _winrtDevice.Dispose();
        base.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX { public uint cbSize; public fixed int rects[8]; public uint flags; public fixed char szDevice[32]; }
    private delegate bool MonitorProc(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorProc proc, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint monitor, MONITORINFOEX* info);
    [DllImport("d3d11")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);
    [DllImport("combase", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out nint hstring);
    [DllImport("combase")] private static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase")] private static extern int RoGetActivationFactory(nint name, ref Guid iid, out nint factory);
}
