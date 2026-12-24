using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BeastSpace.Rendering;

/// <summary>Экран с уже найденным источником: дисплей Windows или окно.</summary>
public sealed record ResolvedScreen(ScreenConfig Config, string? Display, nint Window)
{
    public string Key => Display ?? $"hwnd:{Window}";
}

public sealed record Scene(Workspace Workspace, IReadOnlyList<ResolvedScreen> Screens, bool Stereo);

public sealed record EngineStats(double Fps, double CpuMs, int Width, int Height, bool Stereo, string? GazeScreenId, Vector2 GazeUv, string Captures, double YawDeg, double PitchDeg, double LinkMs = 0);

/// <summary>Кадр в BGRA для снимка экрана.</summary>
public sealed record FrameImage(int Width, int Height, byte[] Pixels);

/// <summary>Поток рендера: захват экранов → поза головы → кадр в очки.</summary>
public sealed class RenderEngine : IDisposable
{
    private readonly DisplayInfo? _target;
    private readonly Func<HeadPose> _poseSource;
    private readonly BridgeClient? _bridge;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _hidden;
    private volatile Scene _scene;
    private int _recenter = 1;
    private TaskCompletionSource<FrameImage>? _snapshot;

    public volatile EngineStats? Stats;
    /// <summary>Поток завершился сам: null — пользователь закрыл окно, иначе ошибка.</summary>
    public event Action<Exception?>? Stopped;

    /// <param name="target">Дисплей очков или null для окна предпросмотра.</param>
    /// <param name="bridge">Если дисплей находится на другом компьютере, кадры уходят туда, а окно здесь не открывается.</param>
    public RenderEngine(DisplayInfo? target, Scene scene, Func<HeadPose> poseSource, BridgeClient? bridge = null)
    {
        _bridge = bridge;
        _target = target;
        _scene = scene;
        _poseSource = poseSource;
        _thread = new Thread(Run) { IsBackground = true, Name = "Рендер", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsPreview => _target is null;
    public DisplayInfo? Target => _target;
    public bool Hidden { get => _hidden; set => _hidden = value; }
    public void SetScene(Scene scene) => _scene = scene;
    public void Recenter() => Interlocked.Exchange(ref _recenter, 1);

    public Task<FrameImage> SnapshotAsync()
    {
        var tcs = new TaskCompletionSource<FrameImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _snapshot, tcs)?.TrySetCanceled();
        return tcs.Task;
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join(5000);
    }

    private void Run()
    {
        Exception? error = null;
        try
        {
            for (int attempt = 0; !_stop; attempt++)
            {
                try { RenderLoop(); break; }
                catch (SharpGen.Runtime.SharpGenException e) when (attempt < 5 && !_stop && IsDeviceLost(e))
                {
                    Log.Warn($"Видеокарта сброшена, перезапускаю рендер: {e.Message}");
                    Thread.Sleep(500);
                }
            }
        }
        catch (Exception e)
        {
            error = e;
            Log.Error("Рендер остановлен", e);
        }
        Interlocked.Exchange(ref _snapshot, null)?.TrySetCanceled();
        if (!_stop) Stopped?.Invoke(error);
    }

    private static bool IsDeviceLost(SharpGen.Runtime.SharpGenException e) =>
        e.ResultCode == Vortice.DXGI.ResultCode.DeviceRemoved || e.ResultCode == Vortice.DXGI.ResultCode.DeviceReset || e.ResultCode == Vortice.DXGI.ResultCode.DeviceHung;

    private unsafe void RenderLoop()
    {
        using var window = _bridge is not null ? null : _target is { } t
            ? new OutputWindow(false, t.X, t.Y, t.Width, t.Height)
            : new OutputWindow(true, 120, 80, 1280, 800);
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        using var adapter = FindAdapter(factory, (_bridge is null ? _target?.DeviceName : null) ?? DisplayManager.GetDisplays().FirstOrDefault(d => d.Primary)?.DeviceName);
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | (_bridge is null ? 0 : DeviceCreationFlags.VideoSupport),
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? created, out ID3D11DeviceContext? createdContext).CheckError();
        using var device = created!;
        using var context = createdContext!;
        using (var mt = device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        Log.Info($"Рендер на {adapter.Description1.Description}, {(window is null ? "вывод через мост" : $"окно {window.Width}×{window.Height}")}.");

        bool tearing = factory.PresentAllowTearing;
        var flags = SwapChainFlags.FrameLatencyWaitableObject | (tearing ? SwapChainFlags.AllowTearing : 0);
        using var swap1 = window is null ? null : factory.CreateSwapChainForHwnd(device, window.Handle, new SwapChainDescription1
        {
            Width = (uint)Math.Max(8, window.Width), Height = (uint)Math.Max(8, window.Height), Format = Format.B8G8R8A8_UNorm, BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput, SampleDescription = SampleDescription.Default, SwapEffect = SwapEffect.FlipDiscard,
            Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore, Flags = flags,
        });
        if (window is not null) factory.MakeWindowAssociation(window.Handle, WindowAssociationFlags.IgnoreAll);
        using var swap = swap1?.QueryInterface<IDXGISwapChain2>();
        if (swap is not null) swap.MaximumFrameLatency = 1;
        nint waitable = swap?.FrameLatencyWaitableObject ?? 0;

        // Кадр для моста шире поля зрения очков: запас нужен, чтобы повернуть его под свежую позу уже на месте.
        var (panelWidth, panelHeight) = _target is { } panel ? (panel.Width, panel.Height) : (1, 1);
        var (videoWidth, videoHeight) = Reprojection.FrameSize(panelWidth, panelHeight, _scene.Stereo);
        using var video = _bridge?.OpenVideo(device, context, videoWidth, videoHeight, _target!.Hz);
        using var frame = video is null ? null : device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)videoWidth, (uint)videoHeight, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
        using var pacer = video is null ? null : new PreciseTimer(_target!.Hz);

        using var painter = new CursorPainter(device);
        using var gpu = new ScreenPipeline(device);
        var captures = new Dictionary<string, ScreenCapture>();
        var retryAt = new Dictionary<string, long>();
        var meshes = new List<(ResolvedScreen Screen, ID3D11Buffer Buffer, Matrix4x4 World)>();
        var view = new ViewController();
        ID3D11RenderTargetView? target = null;
        int bufferWidth = 0, bufferHeight = 0;
        Scene? built = null;
        long previous = Stopwatch.GetTimestamp(), statsAt = previous;
        int frames = 0;
        double cpu = 0;

        try
        {
            while (!_stop)
            {
                if (window is not null)
                {
                    window.Pump();
                    if (window.CloseRequested) return;
                    window.SetVisible(!_hidden);
                }
                video?.SetHidden(_hidden);
                if (_hidden) { Thread.Sleep(50); previous = Stopwatch.GetTimestamp(); continue; }
                if (video is not null)
                {
                    pacer!.Wait();
                    if (!video.WaitReady(1000 / _target!.Hz)) continue;
                }
                else WaitForSingleObject(waitable, 100);
                long start = Stopwatch.GetTimestamp();

                if (window is { Width: < 8 } or { Height: < 8 }) { Thread.Sleep(30); continue; }
                if (window is null) { bufferWidth = videoWidth; bufferHeight = videoHeight; target ??= device.CreateRenderTargetView(frame!); }
                else if (target is null || bufferWidth != window.Width || bufferHeight != window.Height)
                {
                    context.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
                    target?.Dispose();
                    bufferWidth = window.Width;
                    bufferHeight = window.Height;
                    swap!.ResizeBuffers(2, (uint)bufferWidth, (uint)bufferHeight, Format.B8G8R8A8_UNorm, flags).CheckError();
                    using var back = swap.GetBuffer<ID3D11Texture2D>(0);
                    target = device.CreateRenderTargetView(back);
                }

                var scene = _scene;
                if (!ReferenceEquals(scene, built))
                {
                    foreach (var m in meshes) m.Buffer.Dispose();
                    meshes.Clear();
                    // Дальние экраны рисуются первыми, ближние перекрывают их.
                    foreach (var s in scene.Screens.OrderByDescending(s => s.Config.Distance))
                        meshes.Add((s, gpu.CreateMesh(ScreenGeometry.BuildMesh(s.Config)), ScreenGeometry.World(s.Config)));
                    foreach (string gone in captures.Keys.Except(scene.Screens.Select(s => s.Key)).ToList()) { captures[gone].Dispose(); captures.Remove(gone); }
                    built = scene;
                }

                foreach (var s in scene.Screens)
                {
                    if (captures.TryGetValue(s.Key, out var capture) && capture is not GraphicsCapture { Closed: true })
                    {
                        long updating = Stopwatch.GetTimestamp();
                        capture.Update(context);
                        if (Stopwatch.GetElapsedTime(updating).TotalMilliseconds > 50) Log.Warn($"{s.Key}: захват занял {Stopwatch.GetElapsedTime(updating).TotalMilliseconds:F0} мс.");
                        continue;
                    }
                    capture?.Dispose();
                    captures.Remove(s.Key);
                    if (retryAt.TryGetValue(s.Key, out long at) && start < at) continue;
                    try
                    {
                        capture = s.Display is not null
                            ? ScreenCapture.OpenDisplay(device, painter, adapter, s.Display)
                            : GraphicsCapture.ForWindow(device, s.Window);
                        captures[s.Key] = capture;
                        Log.Info($"{s.Config.Name}: захват {capture.Kind} {s.Key}.");
                    }
                    catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or COMException or InvalidOperationException or ArgumentException)
                    {
                        Log.Warn($"{s.Config.Name}: захват не открылся ({e.Message.Trim()} {e.TargetSite?.Name}), повтор через секунду.");
                        retryAt[s.Key] = start + Stopwatch.Frequency;
                    }
                }

                // Позу берём последней, чтобы задержка от движения до картинки была минимальной.
                var ws = scene.Workspace;
                var pose = _poseSource();
                long now = Stopwatch.GetTimestamp();
                float dt = Math.Clamp((float)Stopwatch.GetElapsedTime(previous, now).TotalSeconds, 0.0005f, 0.1f);
                previous = now;
                var raw = pose.Valid ? pose.Orientation : Quaternion.Identity;
                view.Mode = ws.Follow;
                // Через мост поза приходит уже сглаженной.
                view.Smoothing = video is null ? (float)ws.Smoothing / 100 : 0;
                view.FollowThresholdDeg = (float)ws.FollowThreshold;
                view.FollowSpeed = (float)ws.FollowSpeed;
                view.LockRoll = ws.LockRoll;
                if (Interlocked.Exchange(ref _recenter, 0) == 1) { view.Recenter(raw, ws.RecenterPitch); window?.ResetDrag(); }
                if (pose.Valid)
                {
                    float ahead = (float)Stopwatch.GetElapsedTime(pose.Ticks, now).TotalSeconds + (float)(ws.PredictionMs + (video?.LatencyMs ?? 0)) / 1000;
                    raw = HeadFusion.Predict(raw, pose.AngularVelocity, Math.Clamp(ahead, 0, 0.08f));
                }
                var head = view.Update(raw, pose.AngularVelocity.Length(), dt);
                if (IsPreview && window is not null) head = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(window.DragYaw, 0, 0) * head * Quaternion.CreateFromYawPitchRoll(0, window.DragPitch, 0));

                ResolvedScreen? gaze = null;
                Vector2 gazeUv = default;
                foreach (var m in meshes)
                    if (ScreenGeometry.HitTest(m.Screen.Config, m.Screen.Config.HeadLocked ? Quaternion.Identity : head) is { } uv) { gaze = m.Screen; gazeUv = uv; }

                context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
                int eyes = scene.Stereo ? 2 : 1;
                float eyeWidth = bufferWidth / (float)eyes;
                double zoom = ws.Zoom * (IsPreview && window is not null ? window.PreviewZoom : 1);
                float marginX = 1, marginY = 1, tanX, tanY, offsetX = MathF.Tan((float)(ws.OffsetX * Math.PI / 180)), offsetY = MathF.Tan((float)(ws.OffsetY * Math.PI / 180));
                if (video is not null) (marginX, marginY) = (bufferWidth / (float)panelWidth, bufferHeight / (float)panelHeight);
                tanX = ScreenGeometry.TanHalfHorizontal(ws.FovDiagonal) / (float)(zoom / 100);
                tanY = tanX * (bufferHeight / marginY) / (eyeWidth / marginX);
                var projection = ScreenGeometry.ProjectionFromTangents(tanX * marginX, tanY * marginY, offsetX, offsetY);
                gpu.Begin(context, target!);
                for (int eye = 0; eye < eyes; eye++)
                {
                    context.RSSetViewport(new Viewport(eye * eyeWidth, 0, eyeWidth, bufferHeight));
                    float offset = eyes == 2 ? (eye == 0 ? -0.5f : 0.5f) * (float)ws.IpdMm / 1000 : 0;
                    var world = ScreenGeometry.View(head, offset) * projection;
                    var locked = ScreenGeometry.View(Quaternion.Identity, offset) * projection;
                    foreach (var m in meshes)
                    {
                        if (!captures.TryGetValue(m.Screen.Key, out var c) || c.View is null) continue;
                        bool focused = ReferenceEquals(m.Screen, gaze);
                        gpu.Draw(context, m.Buffer, c, new ScreenConstants
                        {
                            Transform = m.World * (m.Screen.Config.HeadLocked ? locked : world),
                            Tone = new((float)ws.Brightness / 100, (float)ws.Contrast / 100, (float)ws.Saturation / 100, (float)Math.Max(0.1, ws.Gamma / 100)),
                            Look = new((float)ws.Warmth / 100, (float)ws.Sharpness / 100, (float)m.Screen.Config.Opacity / 100, focused ? 0 : (float)ws.DimUnfocused / 100),
                            Size = new(c.Width, c.Height, ws.FocusBorder && focused ? 3 : 0, 0),
                        });
                    }
                }
                if (Interlocked.Exchange(ref _snapshot, null) is { } request)
                {
                    using var shown = frame is null ? swap!.GetBuffer<ID3D11Texture2D>(0) : null;
                    request.TrySetResult(ReadBack(device, context, shown ?? frame!));
                }
                cpu += Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                if (video is not null)
                    video.Submit(frame!, new FrameMeta
                    {
                        Head = head, Reference = view.Reference, Smoothing = (float)ws.Smoothing / 100, PredictionSeconds = (float)ws.PredictionMs / 1000,
                        Flags = (ws.LockRoll ? FrameFlags.LockRoll : 0) | (ws.Follow == FollowMode.HeadLocked ? FrameFlags.HeadLocked : 0) | (eyes == 2 ? FrameFlags.Stereo : 0),
                        TanX = tanX, TanY = tanY, OffsetX = offsetX, OffsetY = offsetY, MarginX = marginX, MarginY = marginY,
                    });
                else (ws.VSync || !tearing ? swap!.Present(1, PresentFlags.None) : swap!.Present(0, PresentFlags.AllowTearing)).CheckError();
                frames++;
                double elapsed = Stopwatch.GetElapsedTime(statsAt).TotalSeconds;
                if (elapsed >= 0.25)
                {
                    var (yaw, pitch) = ViewController.YawPitch(head);
                    Stats = new EngineStats(frames / elapsed, cpu / frames, bufferWidth, bufferHeight, eyes == 2, gaze?.Config.Id, gazeUv,
                        string.Join(", ", captures.Select(c => $"{c.Key.TrimStart('\\', '.')}: {c.Value.Kind} {c.Value.Width}×{c.Value.Height} кадров {c.Value.Frames}")),
                        -yaw * 180 / Math.PI, pitch * 180 / Math.PI, video?.LatencyMs ?? 0);
                    frames = 0;
                    cpu = 0;
                    statsAt = Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            foreach (var c in captures.Values) c.Dispose();
            foreach (var m in meshes) m.Buffer.Dispose();
            context.ClearState();
            target?.Dispose();
            context.Flush();
            if (waitable != 0) CloseHandle(waitable);
        }
    }

    internal static IDXGIAdapter1 FindAdapter(IDXGIFactory5 factory, string? deviceName)
    {
        IDXGIAdapter1? first = null;
        for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
        {
            for (uint j = 0; adapter!.EnumOutputs(j, out IDXGIOutput? output).Success; j++)
                using (output)
                    if (output!.Description.DeviceName == deviceName) { first?.Dispose(); return adapter; }
            if (first is null) first = adapter; else adapter.Dispose();
        }
        return first ?? throw new InvalidOperationException("В системе нет видеокарты с поддержкой Direct3D.");
    }

    /// <summary>Название видеокарты, к которой подключён дисплей: на ней же должны жить виртуальные мониторы.</summary>
    public static string AdapterNameFor(string? deviceName)
    {
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        using var adapter = FindAdapter(factory, deviceName);
        return adapter.Description1.Description;
    }

    public static List<string> AdapterNames()
    {
        var names = new List<string>();
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
            using (adapter)
                if ((adapter!.Description1.Flags & AdapterFlags.Software) == 0) names.Add(adapter.Description1.Description);
        return names.Distinct().ToList();
    }

    internal static unsafe FrameImage ReadBack(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D texture)
    {
        var d = texture.Description;
        using var staging = device.CreateTexture2D(new Texture2DDescription(d.Format, d.Width, d.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        context.CopyResource(staging, texture);
        var map = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        var pixels = new byte[d.Width * d.Height * 4];
        for (int y = 0; y < d.Height; y++)
            new ReadOnlySpan<byte>((byte*)map.DataPointer + y * map.RowPitch, (int)d.Width * 4).CopyTo(pixels.AsSpan(y * (int)d.Width * 4));
        context.Unmap(staging, 0);
        return new FrameImage((int)d.Width, (int)d.Height, pixels);
    }

    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}

[StructLayout(LayoutKind.Sequential)]
public struct ScreenConstants
{
    public Matrix4x4 Transform;
    public System.Numerics.Vector4 Tone, Look, Size;
}

/// <summary>Шейдеры и состояния для рисования панелей.</summary>
public sealed class ScreenPipeline : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11InputLayout _layout;
    private readonly ID3D11Buffer _constants;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11BlendState _blend;
    private readonly ID3D11RasterizerState _raster;

    public ScreenPipeline(ID3D11Device device)
    {
        _device = device;
        byte[] vs = ShaderSource.Compile("screen", "VsMain", "vs_5_0");
        _vs = device.CreateVertexShader(vs);
        _ps = device.CreatePixelShader(ShaderSource.Compile("screen", "PsMain", "ps_5_0"));
        _layout = device.CreateInputLayout(
            [new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0), new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 12, 0)], vs);
        _constants = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<ScreenConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        _sampler = device.CreateSamplerState(new SamplerDescription(Filter.Anisotropic, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp, -0.25f, 16, ComparisonFunction.Never, 0, float.MaxValue));
        _blend = device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
        _raster = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
    }

    public ID3D11Buffer CreateMesh(ScreenVertex[] vertices) => _device.CreateBuffer(vertices, BindFlags.VertexBuffer, ResourceUsage.Immutable);

    public void Begin(ID3D11DeviceContext context, ID3D11RenderTargetView target)
    {
        context.OMSetRenderTargets(target);
        context.OMSetBlendState(_blend);
        context.RSSetState(_raster);
        context.IASetInputLayout(_layout);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        context.VSSetShader(_vs);
        context.VSSetConstantBuffer(0, _constants);
        context.PSSetShader(_ps);
        context.PSSetConstantBuffer(0, _constants);
        context.PSSetSampler(0, _sampler);
    }

    public void Draw(ID3D11DeviceContext context, ID3D11Buffer mesh, ScreenCapture capture, in ScreenConstants constants)
    {
        context.UpdateSubresource(constants, _constants);
        context.IASetVertexBuffer(0, mesh, (uint)Marshal.SizeOf<ScreenVertex>());
        context.PSSetShaderResource(0, capture.View!);
        context.Draw((ScreenGeometry.Columns + 1) * 2, 0);
    }

    public void Dispose()
    {
        _vs.Dispose(); _ps.Dispose(); _layout.Dispose(); _constants.Dispose(); _sampler.Dispose(); _blend.Dispose(); _raster.Dispose();
    }
}
