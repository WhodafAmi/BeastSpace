using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BeastSpace.Bridge;

public sealed record ViewerStats(double Fps, double DecodedFps, double TurnDeg, long Decoded);

/// <summary>Показывает в очках кадры другого компьютера, доворачивая последний из них под самую свежую позу головы.</summary>
public sealed class BridgeViewer : IDisposable
{
    private const int Ring = 4;
    private readonly DisplayInfo _display;
    private readonly BridgeVideo _format;
    private readonly bool _windowed;
    private readonly PoseTracker _tracker;
    private readonly Action<int> _shown;
    private readonly BlockingCollection<(FrameMeta Meta, BridgePacket Packet)> _queue = new(16);
    private readonly Lock _gate = new();
    private readonly Thread _render;
    private Thread? _decode;
    private volatile bool _stop;
    private int _latest = -1, _reading = -1;
    private long _decoded;
    private readonly FrameMeta[] _metas = new FrameMeta[Ring];
    private TaskCompletionSource<FrameImage>? _snapshot;

    public volatile bool Hidden;
    /// <summary>Кадр и поза последнего снимка: по ним проверяется точность доворота.</summary>
    public (FrameMeta Meta, Quaternion Head) SnapshotPose { get; private set; }
    /// <summary>Искусственная задержка для проверки доворота.</summary>
    internal static int TestDelayMs;
    /// <summary>Место окна при проверке: за краем стола оно никому не мешает.</summary>
    internal static int TestLeft = 60;
    public volatile ViewerStats? Stats;
    private long _stalls;
    /// <summary>Сколько раз показ пропустил обновление дисплея.</summary>
    public long Stalls => Interlocked.Read(ref _stalls);
    public event Action<Exception>? Failed;

    public BridgeViewer(DisplayInfo display, BridgeVideo format, bool windowed, PoseTracker tracker, Action<int> shown)
    {
        (_display, _format, _windowed, _tracker, _shown) = (display, format, windowed, tracker, shown);
        _render = new Thread(Run) { IsBackground = true, Name = "Мост: показ", Priority = ThreadPriority.Highest };
        _render.SetApartmentState(ApartmentState.MTA);
        _render.Start();
    }

    /// <summary>Забирает пакет себе. Кадр: FrameMeta, затем данные H.264.</summary>
    public void Push(BridgePacket packet)
    {
        try { if (!_stop && _queue.TryAdd((packet.Read<FrameMeta>(), packet), 1000)) return; }
        catch (InvalidOperationException) { }
        packet.Dispose();
    }

    public Task<FrameImage> SnapshotAsync()
    {
        var tcs = new TaskCompletionSource<FrameImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _snapshot, tcs)?.TrySetCanceled();
        return tcs.Task;
    }

    private void Run()
    {
        try { Loop(); }
        catch (Exception e) { if (!_stop) { Log.Error("Мост: показ остановлен", e); Failed?.Invoke(e); } }
        Interlocked.Exchange(ref _snapshot, null)?.TrySetCanceled();
    }

    private void Loop()
    {
        using var window = new OutputWindow(_windowed, _windowed ? TestLeft : _display.X, _windowed ? 60 : _display.Y, _windowed ? 1200 : _display.Width, _windowed ? 780 : _display.Height);
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        using var adapter = RenderEngine.FindAdapter(factory, _display.DeviceName);
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? created, out ID3D11DeviceContext? createdContext).CheckError();
        using var device = created!;
        using var context = createdContext!;
        GpuPriority.Raise(device);
        using (var mt = device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        Log.Info($"Мост: показ на {adapter.Description1.Description}, {_display.Width}×{_display.Height}, поток {_format.Width}×{_format.Height}@{_format.Hz}.");

        using var swap1 = factory.CreateSwapChainForHwnd(device, window.Handle, new SwapChainDescription1
        {
            Width = (uint)_display.Width, Height = (uint)_display.Height, Format = Format.B8G8R8A8_UNorm, BufferCount = 2, BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = SampleDescription.Default, SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore, Flags = SwapChainFlags.FrameLatencyWaitableObject,
        });
        factory.MakeWindowAssociation(window.Handle, WindowAssociationFlags.IgnoreAll);
        using var swap = swap1.QueryInterface<IDXGISwapChain2>();
        swap.MaximumFrameLatency = 1;
        nint waitable = swap.FrameLatencyWaitableObject;
        using var back = swap.GetBuffer<ID3D11Texture2D>(0);
        using var target = device.CreateRenderTargetView(back);
        using var vs = device.CreateVertexShader(ShaderSource.Compile("reproject", "VsMain", "vs_5_0"));
        using var ps = device.CreatePixelShader(ShaderSource.Compile("reproject", "PsMain", "ps_5_0"));
        using var constants = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        using var sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));

        var textures = new ID3D11Texture2D[Ring];
        var views = new ID3D11ShaderResourceView[Ring];
        for (int i = 0; i < Ring; i++)
        {
            textures[i] = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)_format.Width, (uint)_format.Height, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
            views[i] = device.CreateShaderResourceView(textures[i]);
        }
        _decode = new Thread(() => DecodeLoop(device, context, textures)) { IsBackground = true, Name = "Мост: распаковка", Priority = ThreadPriority.AboveNormal };
        _decode.Start();
        long statsAt = Stopwatch.GetTimestamp(), decodedAt = 0;
        int frames = 0;
        long shownAt = 0;
        try
        {
            while (!_stop)
            {
                window.Pump();
                if (window.CloseRequested) throw new OperationCanceledException("Окно показа закрыто.");
                WaitForSingleObject(waitable, 100);
                int index;
                FrameMeta meta;
                lock (_gate) { index = _reading = _latest; meta = index >= 0 ? _metas[index] : default; }
                float turn = 0;
                var head = meta.Head;
                // Поток распаковки пользуется тем же контекстом: состояние конвейера нельзя перемешивать.
                lock (context)
                {
                    context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
                    if (index >= 0 && !Hidden)
                    {
                        // Поза берётся в последний момент: сеть и кодек не влияют на то, как экраны держатся на месте.
                        if (_tracker.TryPredict(meta, out var raw)) head = Reprojection.Head(meta, raw);
                        var delta = Reprojection.Delta(meta, head);
                        turn = 2 * MathF.Acos(Math.Clamp(MathF.Abs(delta.W), 0, 1)) * 180 / MathF.PI;
                        int eyes = meta.Flags.HasFlag(FrameFlags.Stereo) ? 2 : 1;
                        float eyeWidth = _display.Width / (float)eyes;
                        context.OMSetRenderTargets(target);
                        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                        context.VSSetShader(vs);
                        context.PSSetShader(ps);
                        context.PSSetSampler(0, sampler);
                        context.PSSetShaderResource(0, views[index]);
                        context.PSSetConstantBuffer(0, constants);
                        for (int eye = 0; eye < eyes; eye++)
                        {
                            context.RSSetViewport(new Viewport(eye * eyeWidth, 0, eyeWidth, _display.Height));
                            context.UpdateSubresource(new Constants
                            {
                                Delta = Matrix4x4.CreateFromQuaternion(delta), View = new(meta.TanX, meta.TanY, meta.OffsetX, meta.OffsetY),
                                Frame = new(meta.MarginX, meta.MarginY, eye, eyes), Size = new(_format.Width, _format.Height, 0, 0),
                            }, constants);
                            context.Draw(3, 0);
                        }
                        context.PSSetShaderResource(0, (ID3D11ShaderResourceView?)null!);
                    }
                    if (Interlocked.Exchange(ref _snapshot, null) is { } request) { SnapshotPose = (meta, head); request.TrySetResult(RenderEngine.ReadBack(device, context, back)); }
                }
                swap.Present(1, PresentFlags.None).CheckError();
                long present = Stopwatch.GetTimestamp();
                if (shownAt != 0 && Stopwatch.GetElapsedTime(shownAt, present).TotalSeconds > 1.6 / _display.Hz) Interlocked.Increment(ref _stalls);
                shownAt = present;
                frames++;
                double elapsed = Stopwatch.GetElapsedTime(statsAt).TotalSeconds;
                if (elapsed < 0.5) continue;
                long decoded = Interlocked.Read(ref _decoded);
                Stats = new ViewerStats(frames / elapsed, (decoded - decodedAt) / elapsed, turn, decoded);
                (frames, decodedAt, statsAt) = (0, decoded, Stopwatch.GetTimestamp());
            }
        }
        finally
        {
            _stop = true;
            _queue.CompleteAdding();
            _decode.Join(3000);
            foreach (var v in views) v.Dispose();
            foreach (var t in textures) t.Dispose();
            context.ClearState();
            context.Flush();
            CloseHandle(waitable);
        }
    }

    private void DecodeLoop(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D[] textures)
    {
        try
        {
            using var decoder = new VideoDecoder(device, _format.Width, _format.Height, _format.Hz);
            using var converter = new ColorConverter(device, context, _format.Width, _format.Height, _format.Hz, toVideo: false);
            var outputs = textures.Select(converter.OutputView).ToArray();
            var metas = new Dictionary<int, FrameMeta>();
            int next = 0;
            foreach (var (meta, packet) in _queue.GetConsumingEnumerable())
            {
                using (packet)
                {
                    if (_stop) continue;
                    if (TestDelayMs > 0) Thread.Sleep(TestDelayMs / 4);
                    metas[meta.Tag] = meta;
                    decoder.Decode(meta.Tag, packet.Data[Marshal.SizeOf<FrameMeta>()..], (tag, texture, slice) =>
                    {
                        if (!metas.Remove(tag, out var shown)) return;
                        lock (_gate) while (next == _reading || next == _latest) next = (next + 1) % Ring;
                        lock (context) { converter.Convert(texture, slice, outputs[next]); context.Flush(); }
                        lock (_gate) { _metas[next] = shown; _latest = next; }
                        Interlocked.Increment(ref _decoded);
                        _shown(tag);
                    });
                }
            }
            foreach (var o in outputs) o.Dispose();
        }
        catch (Exception e)
        {
            if (_stop) return;
            Log.Error("Мост: распаковка остановлена", e);
            Failed?.Invoke(e);
        }
        finally { while (_queue.TryTake(out var left)) left.Packet.Dispose(); }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _render) _render.Join(5000);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants { public Matrix4x4 Delta; public System.Numerics.Vector4 View, Frame, Size; }
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}

/// <summary>Сглаженная поза очков: одна и та же для рисующего компьютера и для доворота, иначе доворот вернул бы убранное дрожание.</summary>
public sealed class PoseTracker(Func<GlassesLink?> glasses)
{
    private readonly PoseSmoother _smoother = new();
    private readonly Lock _gate = new();
    private long _last;
    private Quaternion _pose = Quaternion.Identity;
    public float Smoothing { get; set; } = 0.3f;

    public HeadPose Update()
    {
        var pose = glasses()?.Pose ?? default;
        lock (_gate)
        {
            if (!pose.Valid) { _smoother.Reset(); _last = 0; return default; }
            if (pose.Ticks != _last)
            {
                float dt = _last == 0 ? 0.002f : Math.Clamp((float)Stopwatch.GetElapsedTime(_last, pose.Ticks).TotalSeconds, 0.0002f, 0.1f);
                _pose = _smoother.Update(pose.Orientation, Smoothing, pose.AngularVelocity.Length(), dt);
                _last = pose.Ticks;
            }
            return pose with { Orientation = _pose };
        }
    }

    public bool TryPredict(in FrameMeta meta, out Quaternion pose)
    {
        Smoothing = meta.Smoothing;
        var p = Update();
        pose = p.Valid ? HeadFusion.Predict(p.Orientation, p.AngularVelocity, HeadFusion.Lead(p.AngularVelocity.Length(), Math.Clamp((float)Stopwatch.GetElapsedTime(p.Ticks).TotalSeconds + meta.PredictionSeconds, 0, 0.08f))) : default;
        return p.Valid;
    }
}
