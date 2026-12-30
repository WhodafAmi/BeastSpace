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
public sealed record ResolvedScreen(ScreenConfig Config, string? Display, nint Window, DisplayInfo? Area = null)
{
    public string Key => Display ?? $"hwnd:{Window}";
}

public sealed record Scene(Workspace Workspace, IReadOnlyList<ResolvedScreen> Screens, bool Stereo);

public sealed record EngineStats(double Fps, double CpuMs, int Width, int Height, bool Stereo, string? GazeScreenId, Vector2 GazeUv, string Captures, double YawDeg, double PitchDeg, double LinkMs = 0, double DrawnFps = 0);

/// <summary>Куда смотрит пользователь в этом кадре. Area — дисплей под взглядом.</summary>
public sealed record GazePoint(string? ScreenId, Vector2 Uv, DisplayInfo? Area, double YawDeg, double PitchDeg);

/// <summary>Какой экран обвести: Id = null — тот, на который смотрят.</summary>
public sealed record ScreenHighlight(string? Id, bool Grabbed)
{
    public static readonly ScreenHighlight None = new("", false), Gaze = new(null, false);
}

/// <summary>Кадр в BGRA для снимка экрана.</summary>
public sealed record FrameImage(int Width, int Height, byte[] Pixels);

/// <summary>Поток рендера: захват экранов → поза головы → кадр в очки.</summary>
public sealed class RenderEngine : IDisposable
{
    private volatile DisplayInfo? _target;
    private int _moved;
    private volatile bool _hold;
    private (FrameImage Image, long Until)? _hint;
    private readonly Lock _hintGate = new();
    private readonly Func<HeadPose> _poseSource;
    private readonly BridgeClient? _bridge;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _hidden;
    private volatile Scene _scene;
    private int _recenter = 1;
    private TaskCompletionSource<FrameImage>? _snapshot;

    public volatile EngineStats? Stats;
    /// <summary>Взгляд в последнем кадре.</summary>
    public volatile GazePoint? Gaze;
    /// <summary>Вызывается каждый кадр из потока рендера.</summary>
    public Action<GazePoint>? GazeMoved;
    public volatile ScreenHighlight Highlight = ScreenHighlight.None;
    /// <summary>Калибровочный узор вместо экранов; null — обычная работа.</summary>
    public volatile CalibrationPattern? Pattern;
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
    /// <summary>Замораживает захват: экраны показывают последний кадр, пока Windows перестраивает дисплеи.</summary>
    public void Hold(bool hold) => _hold = hold;

    /// <summary>Дисплей очков переехал на рабочем столе: окно идёт за ним без перезапуска.</summary>
    public void MoveTo(DisplayInfo target) { _target = target; Interlocked.Exchange(ref _moved, 1); }

    public void ShowHint(FrameImage image, double seconds)
    {
        lock (_hintGate) _hint = (image, Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency));
    }

    public void ClearHint() { lock (_hintGate) _hint = null; }

    public void SetScene(Scene scene) => _scene = scene;

    private readonly Lock _headGate = new();
    private Quaternion _head = Quaternion.Identity;

    /// <summary>Куда попадает луч указки: курс и высота в градусах от центра пространства.</summary>
    public GazePoint Aim(double yaw, double pitch)
    {
        var scene = _scene;
        Quaternion head;
        lock (_headGate) head = _head;
        var ray = Pointing.Ray(yaw, pitch);
        ResolvedScreen? hit = null;
        Vector2 at = default;
        // Ближние перекрывают дальние, как при отрисовке.
        foreach (var s in scene.Screens.OrderByDescending(s => s.Config.Distance))
            if (ScreenGeometry.HitTest(s.Config, s.Config.HeadLocked ? Quaternion.Conjugate(head) * ray : ray, scene.Workspace.Surface) is { } uv) (hit, at) = (s, uv);
        return new GazePoint(hit?.Config.Id, hit is null ? at : StereoContent.ToSource(hit.Config, at), hit?.Area, yaw, pitch);
    }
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
                try { if (RenderLoop()) attempt = -1; else break; }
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

    /// <summary>true — изменился способ показа, цикл надо начать заново.</summary>
    private unsafe bool RenderLoop()
    {
        // Кадр, собранный самой Windows, не рвётся ни при каких настройках видеодрайвера.
        bool guard = _bridge is null && _target is not null && _scene.Workspace is { TearGuard: true, VSync: true }, vsync = _scene.Workspace.VSync;
        using var window = _bridge is not null ? null : _target is { } t
            ? new OutputWindow(false, t.X, t.Y, t.Width, t.Height)
            : new OutputWindow(true, 120, 80, 1280, 800);
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        using var adapter = FindAdapter(factory, (_bridge is null ? _target?.DeviceName : null) ?? DisplayManager.GetDisplays().FirstOrDefault(d => d.Primary)?.DeviceName);
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | (_bridge is null ? 0 : DeviceCreationFlags.VideoSupport),
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? created, out ID3D11DeviceContext? createdContext).CheckError();
        using var device = created!;
        using var context = createdContext!;
        GpuPriority.Raise(device);
        using (var mt = device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        Log.Info($"Рендер на {adapter.Description1.Description}, {(window is null ? "вывод через мост" : $"окно {window.Width}×{window.Height}")}.");

        bool tearing = !vsync && factory.PresentAllowTearing;
        var flags = guard ? SwapChainFlags.None : SwapChainFlags.FrameLatencyWaitableObject | (tearing ? SwapChainFlags.AllowTearing : 0);
        uint buffers = guard ? 1u : 3u;
        using var swap1 = window is null ? null : factory.CreateSwapChainForHwnd(device, window.Handle, new SwapChainDescription1
        {
            Width = (uint)Math.Max(8, window.Width), Height = (uint)Math.Max(8, window.Height), Format = Format.B8G8R8A8_UNorm, BufferCount = buffers,
            BufferUsage = Usage.RenderTargetOutput, SampleDescription = SampleDescription.Default, SwapEffect = guard ? SwapEffect.Discard : SwapEffect.FlipDiscard,
            Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore, Flags = flags,
        });
        if (window is not null) factory.MakeWindowAssociation(window.Handle, WindowAssociationFlags.IgnoreAll);
        using var swap = swap1?.QueryInterface<IDXGISwapChain2>();
        if (guard) { using var dxgi = device.QueryInterface<IDXGIDevice1>(); dxgi.MaximumFrameLatency = 1; }
        else if (swap is not null) swap.MaximumFrameLatency = 1;
        nint waitable = guard ? 0 : swap?.FrameLatencyWaitableObject ?? 0;
        if (window is not null) Log.Info($"Показ: {(guard ? "кадр собирает Windows" : vsync ? "напрямую, с синхронизацией" : tearing ? "напрямую, без синхронизации" : "напрямую")}.");

        // Кадр для моста шире поля зрения очков: запас нужен, чтобы повернуть его под свежую позу уже на месте.
        var (panelWidth, panelHeight) = _target is { } panel ? (panel.Width, panel.Height) : (1, 1);
        double detail = Reprojection.FitDetail(panelWidth, panelHeight, _target?.Hz ?? 60, _scene.Stereo, _bridge?.Detail ?? 1);
        var (videoWidth, videoHeight) = Reprojection.FrameSize(panelWidth, panelHeight, _scene.Stereo, detail);
        // Хозяин умеет расставить экраны сам: шлём их плоскими, а поворот головы считает он. Узору калибровки нужен готовый вид.
        bool WantAtlas() => _bridge?.State?.Atlas == true && Pattern is null;
        bool atlas = WantAtlas();
        // Экран закрепляют сами очки: нужен один плоский монитор — тот, где мышь, — а поворот головы не считает никто из нас.
        bool WantFlat() => WantAtlas() && _bridge?.State?.Native == true;
        bool flat = WantFlat();
        if (atlas) (videoWidth, videoHeight) = flat ? (1920, 1088) : (Atlas.Width, Atlas.Height);
        using var video = _bridge?.OpenVideo(device, context, videoWidth, videoHeight, _target!.Hz);
        using var frame = video is null ? null : device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)videoWidth, (uint)videoHeight, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
        using var pacer = video is null ? null : new PreciseTimer(_target!.Hz);

        using var painter = new CursorPainter(device);
        using var gpu = new ScreenPipeline(device);
        using var sky = new SkyPainter(device);
        using var idle = new PreciseTimer(_target?.Hz ?? 60);
        // Windows собирает кадры в такт основному монитору: с ним на 200 Гц очкам на 120 Гц досталась бы лишняя половина работы.
        // Предел чуть выше частоты очков, чтобы не спорить с настоящей синхронизацией.
        using var limit = _target is { } paced && window is not null && vsync ? new PreciseTimer(paced.Hz * 1.02 / (_scene.Workspace.HalfRate ? 2 : 1)) : null;
        bool half = _scene.Workspace.HalfRate;
        var outputs = new CurrentAdapter(factory, adapter);
        var captures = new Dictionary<string, ScreenCapture>();
        var retry = new Dictionary<string, (long At, int Failures, string Error)>();
        var polled = new Dictionary<string, long>();
        var meshes = new List<SpacePanel>();
        (Quaternion Head, long Frames, Scene? Scene, ScreenHighlight Highlight, object? Hint, CalibrationPattern? Pattern, string? Gaze) drawn = default;
        using var tile = atlas ? device.CreateBuffer(FlatTile(), BindFlags.VertexBuffer, ResourceUsage.Immutable) : null;
        (Scene? Scene, object? Hint, SpacePanel? Shown) laid = default;
        SpacePanel? underMouse = null;
        ((int X, int Y, int Width, int Height) Place, SpacePanel Panel)[] tiles = [];
        (FrameImage Image, StillImage Texture, SpacePanel Panel)? hint = null;
        bool slot = false;
        int skipped = 0;
        var seen = Quaternion.Identity;
        float seenRadius = 180;
        var view = new ViewController();
        ID3D11RenderTargetView? target = null;
        int bufferWidth = 0, bufferHeight = 0;
        Scene? built = null;
        long previous = Stopwatch.GetTimestamp(), statsAt = previous, centered = 0;
        int frames = 0;
        double cpu = 0;
        string? focus = null;
        long sentAt = 0;
        int still = 0;
        var keeper = new PoseKeeper();

        try
        {
            while (!_stop)
            {
                if (window is not null)
                {
                    window.Pump();
                    if (window.CloseRequested) return false;
                    if (Interlocked.Exchange(ref _moved, 0) == 1 && _target is { } moved) window.MoveTo(moved.X, moved.Y);
                    window.SetVisible(!_hidden);
                }
                video?.SetHidden(_hidden);
                // Очки могли переподключиться и за время, пока картинка скрыта.
                if (_hidden) { keeper.Take(_poseSource(), view, _scene.Workspace.RecenterPitch); Thread.Sleep(50); previous = Stopwatch.GetTimestamp(); continue; }
                if (video is not null)
                {
                    pacer!.Wait();
                    // Каждый второй кадр: доворот на компьютере с очками всё равно идёт с их полной частотой.
                    if (_scene.Workspace.HalfRate) pacer.Wait();
                    if (!video.WaitReady(1000 / _target!.Hz)) continue;
                }
                else if (waitable != 0 && !slot) { WaitForSingleObject(waitable, 100); slot = true; }
                long start = Stopwatch.GetTimestamp();

                if (window is { Width: < 8 } or { Height: < 8 }) { Thread.Sleep(30); continue; }
                if (window is null) { bufferWidth = videoWidth; bufferHeight = videoHeight; target ??= device.CreateRenderTargetView(frame!); }
                else if (target is null || bufferWidth != window.Width || bufferHeight != window.Height)
                {
                    context.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
                    target?.Dispose();
                    bufferWidth = window.Width;
                    bufferHeight = window.Height;
                    swap!.ResizeBuffers(buffers, (uint)bufferWidth, (uint)bufferHeight, Format.B8G8R8A8_UNorm, flags).CheckError();
                    using var back = swap.GetBuffer<ID3D11Texture2D>(0);
                    target = device.CreateRenderTargetView(back);
                }

                var scene = _scene;
                if (!ReferenceEquals(scene, built))
                {
                    if (video is null && _target is not null && scene.Workspace is var w && ((w.TearGuard && w.VSync) != guard || w.VSync != vsync || w.HalfRate != half)) return true;
                    foreach (var m in meshes) m.Buffer.Dispose();
                    meshes.Clear();
                    // Дальние экраны рисуются первыми, ближние перекрывают их.
                    foreach (var s in scene.Screens.OrderByDescending(s => s.Config.Distance)) meshes.Add(gpu.CreatePanel(s, scene.Workspace.Surface));
                    foreach (string gone in captures.Keys.Except(scene.Screens.Select(s => s.Key)).ToList()) { captures[gone].Dispose(); captures.Remove(gone); }
                    built = scene;
                }

                bool hasCursor = GetCursorPos(out var cursor);
                foreach (var m in meshes)
                {
                    if (_hold) break;
                    var s = m.Screen;
                    if (captures.TryGetValue(s.Key, out var capture) && capture is not GraphicsCapture { Closed: true })
                    {
                        // Экраны за спиной обновляются четыре раза в секунду: копировать их каждый кадр незачем.
                        if (!m.IsVisible(seen, seenRadius) && polled.TryGetValue(s.Key, out long last) && start - last < Stopwatch.Frequency / 4) continue;
                        // Экраны, на которые не смотрят, обновляются реже. Тот, где мышь, — всегда полностью.
                        int slow = scene.Workspace.UnfocusedFps;
                        if (slow > 0 && focus is not null && s.Config.Id != focus && !(hasCursor && s.Area is { } a && cursor.X >= a.X && cursor.X < a.X + a.Width && cursor.Y >= a.Y && cursor.Y < a.Y + a.Height)
                            && polled.TryGetValue(s.Key, out long shown) && start - shown < Stopwatch.Frequency / slow) continue;
                        polled[s.Key] = start;
                        long updating = Stopwatch.GetTimestamp();
                        capture.Update(context);
                        if (Stopwatch.GetElapsedTime(updating).TotalMilliseconds > 50) Log.Warn($"{s.Key}: захват занял {Stopwatch.GetElapsedTime(updating).TotalMilliseconds:F0} мс.");
                        continue;
                    }
                    capture?.Dispose();
                    captures.Remove(s.Key);
                    if (retry.TryGetValue(s.Key, out var wait) && start < wait.At) continue;
                    try
                    {
                        capture = s.Display is not null
                            ? ScreenCapture.OpenDisplay(device, painter, outputs.Get(), s.Display)
                            : GraphicsCapture.ForWindow(device, s.Window);
                        captures[s.Key] = capture;
                        retry.Remove(s.Key);
                        Log.Info($"{s.Config.Name}: захват {capture.Kind} {s.Key}.");
                    }
                    catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or COMException or InvalidOperationException or ArgumentException)
                    {
                        // Свежий монитор Windows отдаёт для захвата не сразу. Пауза растёт до 5 секунд, а в журнал попадает только новая причина.
                        int failures = wait.Failures + 1;
                        string error = $"{e.Message.Trim()} {e.TargetSite?.Name}";
                        if (error != wait.Error) Log.Warn($"{s.Config.Name}: захват {s.Key} не открылся ({error}), буду повторять.");
                        retry[s.Key] = (Stopwatch.GetTimestamp() + Stopwatch.Frequency * Math.Min(5, failures), failures, error);
                    }
                }

                // Позу берём последней, чтобы задержка от движения до картинки была минимальной.
                var ws = scene.Workspace;
                var pattern = Pattern;
                if (atlas != WantAtlas() || flat != WantFlat()) return true;
                var pose = keeper.Take(_poseSource(), view, ws.RecenterPitch);
                long now = Stopwatch.GetTimestamp();
                float dt = Math.Clamp((float)Stopwatch.GetElapsedTime(previous, now).TotalSeconds, 0.0005f, 0.1f);
                previous = now;
                var raw = pose.Orientation;
                view.Mode = pattern is null ? ws.Follow : FollowMode.Anchored;
                // Через мост поза приходит уже сглаженной.
                view.Smoothing = video is null ? (float)ws.Smoothing / 100 : 0;
                view.FollowThresholdDeg = (float)ws.FollowThreshold;
                view.FollowSpeed = (float)ws.FollowSpeed;
                view.LockRoll = pattern is null && ws.LockRoll;
                if (Interlocked.Exchange(ref _recenter, 0) == 1)
                {
                    // Центрируют обычно, глядя на один и тот же экран: разница с прошлым разом и есть увод.
                    float turned = MathF.IEEERemainder(ViewController.YawPitch(raw).Yaw - ViewController.YawPitch(view.Reference).Yaw, 2 * MathF.PI) * 180 / MathF.PI;
                    Log.Info($"Центр: {(centered == 0 ? "первый раз" : $"поворот от прежнего {-turned:F1}° за {Stopwatch.GetElapsedTime(centered, now).TotalMinutes:F1} мин")}.");
                    centered = now;
                    view.Recenter(raw, ws.RecenterPitch);
                    window?.ResetDrag();
                }
                if (pose.Valid)
                {
                    float ahead = (float)Stopwatch.GetElapsedTime(pose.Ticks, now).TotalSeconds + (float)(ws.PredictionMs + (video?.LatencyMs ?? 0)) / 1000;
                    raw = HeadFusion.Predict(raw, pose.AngularVelocity, HeadFusion.Lead(pose.AngularVelocity.Length(), Math.Clamp(ahead, 0, 0.08f)));
                }
                var head = view.Update(raw, pose.AngularVelocity.Length(), dt);
                if (IsPreview && window is not null) head = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(window.DragYaw, 0, 0) * head * Quaternion.CreateFromYawPitchRoll(0, window.DragPitch, 0));

                lock (_headGate) _head = head;
                ResolvedScreen? gaze = null;
                Vector2 gazeUv = default;
                foreach (var m in meshes)
                    if (ScreenGeometry.HitTest(m.Screen.Config, m.Screen.Config.HeadLocked ? Quaternion.Identity : head, ws.Surface) is { } uv) { gaze = m.Screen; gazeUv = uv; }
                var (headYaw, headPitch) = ViewController.YawPitch(head);
                var look = new GazePoint(gaze?.Config.Id, gaze is null ? gazeUv : StereoContent.ToSource(gaze.Config, gazeUv), gaze?.Area, -headYaw * 180 / Math.PI, headPitch * 180 / Math.PI);
                if (flat) (gaze, look) = (null, new GazePoint(null, default, null, 0, 0));
                Gaze = look;
                // Взгляд в просвет между экранами не должен замедлять тот, что читали секунду назад.
                focus = gaze?.Config.Id ?? focus;
                // Взгляд при закреплении очками неизвестен: курсор по нему не водим.
                if (!flat) GazeMoved?.Invoke(look);

                (FrameImage Image, long Until)? wanted;
                lock (_hintGate) { if (_hint is { } h && h.Until < now) _hint = null; wanted = _hint; }
                if (!ReferenceEquals(wanted?.Image, hint?.Image))
                {
                    hint?.Texture.Dispose();
                    hint?.Panel.Buffer.Dispose();
                    hint = wanted is { } text ? (text.Image, new StillImage(device, context, text.Image), gpu.CreatePanel(HintScreen(text.Image, ws), SpaceSurface.Sphere)) : null;
                }
                seen = head;
                var highlight = Highlight;
                if (flat)
                {
                    var hit = meshes.FirstOrDefault(m => hasCursor && m.Screen.Area is { } a && cursor.X >= a.X && cursor.X < a.X + a.Width && cursor.Y >= a.Y && cursor.Y < a.Y + a.Height);
                    underMouse = hit ?? (underMouse is not null && meshes.Contains(underMouse) ? underMouse : meshes.FirstOrDefault());
                }
                bool relaid = atlas && !(ReferenceEquals(laid.Scene, scene) && ReferenceEquals(laid.Hint, hint?.Image) && ReferenceEquals(laid.Shown, underMouse));
                if (relaid)
                {
                    laid = (scene, hint?.Image, underMouse);
                    SpacePanel[] panels = flat ? (underMouse is null ? [] : [underMouse]) : hint is { } shownHint ? [.. meshes, shownHint.Panel] : [.. meshes];
                    var places = flat
                        ? [.. panels.Select(p => { double k = Math.Min(1, Math.Min(1920.0 / p.Screen.Config.Width, 1080.0 / p.Screen.Config.Height)); return (X: 0, Y: 0, Width: (int)(p.Screen.Config.Width * k), Height: (int)(p.Screen.Config.Height * k)); })]
                        : Atlas.Place([.. panels.Select(p => (p.Screen.Config.Width, p.Screen.Config.Height))]);
                    tiles = [.. panels.Select((p, i) => (places[i], p))];
                    video!.SendLayout(new AtlasLayout(0, ws.Surface, ws.IpdMm, ws.NeckModel, ws.SwapEyes, ws.Background, ws.BackgroundBrightness,
                        [.. tiles.Select(t => new AtlasScreen(t.Panel.Screen.Config, t.Place.Width / (float)videoWidth, t.Place.Height / (float)videoHeight, t.Place.X / (float)videoWidth, t.Place.Y / (float)videoHeight))], flat));
                }
                sky.Prepare(context, ws);
                long captured = sky.Version;
                foreach (var c in captures.Values) captured += c.Frames;
                // Голова неподвижна и на экранах ничего не изменилось: прежний кадр ещё верен, видеокарта отдыхает.
                // Через мост доворот идёт там же, где очки, поэтому малые повороты нового кадра не требуют. Но сначала несколько
                // кадров подряд доводят чёткость картинки у кодировщика, а дальше кадр уходит хотя бы десять раз в секунду.
                // В общем кадре поворот головы ничего не меняет: новый нужен, только когда переехал центр или взгляд.
                var turnedTo = flat ? Quaternion.Identity : atlas ? view.Reference : head;
                bool unchanged = target is not null && _snapshot is null && !relaid && (!atlas || flat || drawn.Gaze == gaze?.Config.Id) && ReferenceEquals(drawn.Scene, scene) && drawn.Frames == captured && drawn.Highlight == highlight && ReferenceEquals(drawn.Hint, hint?.Image) && ReferenceEquals(drawn.Pattern, pattern)
                    && AngleBetween(drawn.Head, turnedTo) < (video is null ? 0.00008f : 0.003f);
                still = unchanged ? still + 1 : 0;
                if (unchanged && (video is null || still > 12 && Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds < 100))
                {
                    skipped++;
                    Report();
                    // Через мост такт уже отмерил свой таймер.
                    if (video is null) idle.Wait();
                    continue;
                }
                // Пока картинка «та же», угол отсчитывается от последнего нарисованного кадра, а не от предыдущего такта.
                drawn = (turnedTo, captured, scene, highlight, hint?.Image, pattern, gaze?.Config.Id);
                sentAt = now;

                context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
                int eyes = scene.Stereo ? 2 : 1;
                float eyeWidth = bufferWidth / (float)eyes;
                double zoom = (pattern is null ? ws.Zoom : 100) * (IsPreview && window is not null ? window.PreviewZoom : 1);
                float marginX = 1, marginY = 1, tanX, tanY, offsetX = MathF.Tan((float)(ws.OffsetX * Math.PI / 180)), offsetY = MathF.Tan((float)(ws.OffsetY * Math.PI / 180));
                if (video is not null && !atlas) (marginX, marginY) = ((float)(bufferWidth / (panelWidth * detail)), (float)(bufferHeight / (panelHeight * detail)));
                tanX = ScreenGeometry.TanHalfHorizontal(ws.FovDiagonal) / (float)(zoom / 100);
                // Общий кадр своих пропорций поля зрения не имеет: они от дисплея очков.
                tanY = atlas ? tanX * panelHeight * eyes / panelWidth : tanX * (bufferHeight / marginY) / (eyeWidth / marginX);
                var projection = ScreenGeometry.ProjectionFromTangents(tanX * marginX, tanY * marginY, offsetX, offsetY);
                seenRadius = MathF.Atan(MathF.Sqrt(tanX * tanX * marginX * marginX + tanY * tanY * marginY * marginY)) * 180 / MathF.PI + 6 + pose.AngularVelocity.Length() * 6
                    // Хозяин общего кадра поворачивает голову раньше, чем мы об этом узнаём: захватываем и то, что сбоку.
                    + (flat ? 360 : atlas ? 40 : 0);
                float pixels = eyeWidth / marginX / (2 * tanX);
                if (!atlas) foreach (var m in meshes)
                    if (m.IsVisible(head, seenRadius) && captures.TryGetValue(m.Screen.Key, out var c) && m.IsShrunk(c, pixels)) c.EnsureMips(context);
                var bars = pattern?.Bars(tanX, eyeWidth / marginX / (bufferHeight / marginY), ws.IpdMm);
                var kernel = TextFilter.Weights(ws.Sharpness) with { W = ws.CleanText ? 1 : 0 };
                if (atlas)
                {
                    gpu.Begin(context, target!);
                    foreach (var (place, tiled) in tiles)
                    {
                        var s = tiled.Screen;
                        ScreenCapture? c = hint is { } own && ReferenceEquals(own.Panel, tiled) ? own.Texture : captures.GetValueOrDefault(s.Key);
                        if (c?.View is null) continue;
                        bool shrunk = c.Width > place.Width * 2;
                        if (shrunk) { c.EnsureMips(context); gpu.Begin(context, target!); }
                        bool focused = flat || ReferenceEquals(s, gaze), marked = !flat && (highlight.Id is null ? focused : highlight.Id == s.Config.Id);
                        context.RSSetViewport(new Viewport(place.X, place.Y, place.Width, place.Height));
                        gpu.Draw(context, tile!, c, new ScreenConstants
                        {
                            Transform = Matrix4x4.Identity,
                            Tone = new((float)ws.Brightness / 100, (float)ws.Contrast / 100, (float)ws.Saturation / 100, (float)Math.Max(0.1, ws.Gamma / 100)),
                            Look = new((float)ws.Warmth / 100, 0, (float)s.Config.Opacity / 100, focused || s.Config.HeadLocked ? 0 : (float)ws.DimUnfocused / 100),
                            Size = new(c.Width, c.Height, marked ? 6 : ws.FocusBorder && focused ? 3 : 0, shrunk ? 1 : 0),
                            Frame = marked && highlight.Grabbed ? new(1, 0.6f, 0.1f, 1) : new(0.15f, 0.65f, 1, 1),
                            Kernel = s.Config.Content == ScreenContent.Flat ? kernel : kernel with { W = 0 },
                            Part = new(1, 1, 0, 0),
                        });
                    }
                }
                else for (int eye = 0; eye < eyes; eye++)
                {
                    context.RSSetViewport(new Viewport(eye * eyeWidth, 0, eyeWidth, bufferHeight));
                    // Номер глаза, для которого рисуем, и место его кадра обычно совпадают.
                    int side = eyes == 2 && (pattern?.PreviewSwap ?? ws.SwapEyes) ? 1 - eye : eye;
                    float offset = eyes == 2 ? (side == 0 ? -0.5f : 0.5f) * (float)ws.IpdMm / 1000 : 0;
                    var world = ScreenGeometry.View(head, offset, ws.NeckModel) * projection;
                    var locked = ScreenGeometry.View(Quaternion.Identity, offset) * projection;
                    if (bars is not null)
                        // Узор ложится прямо на картинку очков. Линия «в комнате» одна проходит обычный путь: на ней и проверяется слежение.
                        sky.DrawPattern(context, target!, bars, side, pattern!.HeadLocked ? Matrix4x4.CreateScale(1 / marginX, 1 / marginY, 1)
                            : Matrix4x4.CreateScale((float)pattern.Distance) * Matrix4x4.CreateTranslation(0, 0, -(float)pattern.Distance) * world);
                    else sky.DrawSky(context, target!, ws, head, tanX * marginX, tanY * marginY, offsetX, offsetY, eyeWidth);
                    gpu.Begin(context, target!);
                    foreach (var m in meshes)
                    {
                        if (bars is not null) break;
                        if (!captures.TryGetValue(m.Screen.Key, out var c) || c.View is null || !m.IsVisible(head, seenRadius)) continue;
                        bool focused = ReferenceEquals(m.Screen, gaze), marked = highlight.Id is null ? focused : highlight.Id == m.Screen.Config.Id;
                        gpu.Draw(context, m.Buffer, c, new ScreenConstants
                        {
                            Transform = m.World * (m.Screen.Config.HeadLocked ? locked : world),
                            Tone = new((float)ws.Brightness / 100, (float)ws.Contrast / 100, (float)ws.Saturation / 100, (float)Math.Max(0.1, ws.Gamma / 100)),
                            Look = new((float)ws.Warmth / 100, 0, (float)m.Screen.Config.Opacity / 100, focused ? 0 : (float)ws.DimUnfocused / 100),
                            Size = new(c.Width, c.Height, marked ? 6 : ws.FocusBorder && focused ? 3 : 0, m.IsShrunk(c, pixels) ? 1 : 0),
                            Frame = marked && highlight.Grabbed ? new(1, 0.6f, 0.1f, 1) : new(0.15f, 0.65f, 1, 1),
                            Kernel = m.Screen.Config.Content == ScreenContent.Flat ? kernel : kernel with { W = 0 },
                            Part = StereoContent.Part(m.Screen.Config.Content, side, m.Screen.Config.SwapEyes),
                        });
                    }
                    if (hint is { } note)
                        gpu.Draw(context, note.Panel.Buffer, note.Texture, new ScreenConstants { Transform = note.Panel.World * locked, Tone = new(1, 1, 1, 1), Look = new(0, 0, 0.92f, 0), Size = new(note.Texture.Width, note.Texture.Height, 0, 0), Kernel = kernel, Part = new(1, 1, 0, 0) });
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
                        Flags = (atlas ? FrameFlags.Atlas : 0) | (view.LockRoll ? FrameFlags.LockRoll : 0) | (view.Mode == FollowMode.HeadLocked || pattern is { HeadLocked: true } ? FrameFlags.HeadLocked : 0) | (eyes == 2 ? FrameFlags.Stereo : 0),
                        TanX = tanX, TanY = tanY, OffsetX = offsetX, OffsetY = offsetY, MarginX = marginX, MarginY = marginY,
                    });
                else (tearing ? swap!.Present(0, PresentFlags.AllowTearing) : swap!.Present(ws.HalfRate ? 2u : 1u, PresentFlags.None)).CheckError();
                slot = false;
                limit?.Wait();
                frames++;
                Report();

                void Report()
                {
                    double elapsed = Stopwatch.GetElapsedTime(statsAt).TotalSeconds;
                    if (elapsed < 0.25) return;
                    Stats = new EngineStats((frames + skipped) / elapsed, frames == 0 ? 0 : cpu / frames, bufferWidth, bufferHeight, scene.Stereo, gaze?.Config.Id, gazeUv,
                        string.Join(", ", captures.Select(c => $"{c.Key.TrimStart('\\', '.')}: {c.Value.Kind} {c.Value.Width}×{c.Value.Height} кадров {c.Value.Frames}")),
                        look.YawDeg, look.PitchDeg, video?.LatencyMs ?? 0, frames / elapsed);
                    frames = skipped = 0;
                    cpu = 0;
                    statsAt = Stopwatch.GetTimestamp();
                }
            }
            return false;
        }
        finally
        {
            foreach (var c in captures.Values) c.Dispose();
            foreach (var m in meshes) m.Buffer.Dispose();
            hint?.Texture.Dispose();
            hint?.Panel.Buffer.Dispose();
            outputs.Dispose();
            context.ClearState();
            target?.Dispose();
            context.Flush();
            if (waitable != 0) CloseHandle(waitable);
        }
    }

    private struct POINT { public int X, Y; }
    [DllImport("user32")] private static extern bool GetCursorPos(out POINT point);

    private static float AngleBetween(Quaternion a, Quaternion b)
    {
        var d = Quaternion.Conjugate(a) * b;
        return 2 * new Vector3(d.X, d.Y, d.Z).Length();
    }

    /// <summary>Подсказка висит перед глазами чуть ниже центра, пиксель в пиксель.</summary>
    /// <summary>Плоская картинка во всю область вывода — той же полосой, что и панели экранов.</summary>
    private static ScreenVertex[] FlatTile()
    {
        var v = new ScreenVertex[(ScreenGeometry.Columns + 1) * 2];
        for (int i = 0; i <= ScreenGeometry.Columns; i++)
        {
            float u = i / (float)ScreenGeometry.Columns;
            v[i * 2] = new(new(u * 2 - 1, 1, 0.5f), new(u, 0));
            v[i * 2 + 1] = new(new(u * 2 - 1, -1, 0.5f), new(u, 1));
        }
        return v;
    }

    private static ResolvedScreen HintScreen(FrameImage image, Workspace ws)
    {
        var s = new ScreenConfig { Width = image.Width, Height = image.Height, Pitch = -9, HeadLocked = true };
        s.SetPixelPerfect(ws.FovDiagonal);
        return new(s, null, 0);
    }

    /// <summary>
    /// Список выходов видеокарты застывает в момент создания фабрики. Мониторы, добавленные позже, видны только через новую:
    /// иначе быстрый захват считает их чужими и уступает медленному.
    /// </summary>
    private sealed class CurrentAdapter(IDXGIFactory5 factory, IDXGIAdapter1 adapter) : IDisposable
    {
        private readonly object _id = adapter.Description1.Luid;
        private IDXGIFactory5? _factory;
        private IDXGIAdapter1? _adapter;

        public IDXGIAdapter1 Get()
        {
            if ((_factory ?? factory).IsCurrent) return _adapter ?? adapter;
            Dispose();
            _factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
            for (uint i = 0; _factory.EnumAdapters1(i, out IDXGIAdapter1? a).Success; i++)
                if (_id.Equals(a!.Description1.Luid)) return _adapter = a; else a.Dispose();
            return adapter;
        }

        public void Dispose() { _adapter?.Dispose(); _factory?.Dispose(); (_adapter, _factory) = (null, null); }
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

    /// <summary>
    /// Плотность мониторов «Авто»: отдельной видеокарте хватает сил на вдвое более плотные, встроенной — на полуторные.
    /// </summary>
    public static double AutoDensity(string? deviceName)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
            using var adapter = FindAdapter(factory, deviceName);
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, [FeatureLevel.Level_11_0], out ID3D11Device? device).CheckError();
            using (device) return device!.CheckFeatureSupport<FeatureDataD3D11Options2>(Vortice.Direct3D11.Feature.D3D11Options2).UnifiedMemoryArchitecture ? 1.5 : 2;
        }
        catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or InvalidOperationException) { return 1.5; }
    }

    /// <summary>Какие дисплеи к какой видеокарте относит DXGI: по этому видно, почему захват пошёл запасным путём.</summary>
    public static string DescribeOutputs()
    {
        var lines = new List<string>();
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory5>(false);
        for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
            using (adapter)
            {
                var names = new List<string>();
                for (uint j = 0; adapter!.EnumOutputs(j, out IDXGIOutput? output).Success; j++)
                    using (output) names.Add($"{output!.Description.DeviceName.TrimStart('\\', '.')}{(output.Description.AttachedToDesktop ? "" : " не на столе")}");
                lines.Add($"{adapter.Description1.Description}: {string.Join(' ', names)}");
            }
        return string.Join("; ", lines);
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
    public System.Numerics.Vector4 Tone, Look, Size, Frame, Kernel, Part;
}

/// <summary>Экран, готовый к рисованию.</summary>
public sealed record SpacePanel(ResolvedScreen Screen, ID3D11Buffer Buffer, Matrix4x4 World, Vector3 Direction, float Radius)
{
    /// <summary>Попадает ли экран в круг заданного радиуса (градусы) вокруг взгляда.</summary>
    public bool IsVisible(Quaternion head, float radius) => Screen.Config.HeadLocked || Radius + radius >= 180
        || MathF.Acos(Math.Clamp(Vector3.Dot(Direction, Vector3.Transform(-Vector3.UnitZ, head)), -1, 1)) * 180 / MathF.PI < Radius + radius;

    /// <summary>Экран показан больше чем вдвое мельче своих пикселей: без уменьшенных копий он рябит.</summary>
    public bool IsShrunk(ScreenCapture source, float pixelsPerUnit) => source.Width > 2.1 * Screen.Config.WidthMeters / Math.Max(0.1, Screen.Config.Distance) * pixelsPerUnit;
}

/// <summary>Шейдеры и состояния для рисования панелей.</summary>
public sealed class ScreenPipeline : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11InputLayout _layout;
    private readonly ID3D11Buffer _constants;
    private readonly ID3D11SamplerState _smooth;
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
        _smooth = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        _blend = device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
        _raster = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
    }

    public SpacePanel CreatePanel(ResolvedScreen screen, SpaceSurface surface)
    {
        var s = screen.Config;
        var vertices = ScreenGeometry.BuildMesh(s);
        var world = ScreenGeometry.World(s, surface);
        var center = Vector3.Normalize(Vector3.Transform(Vector3.Zero, world));
        float radius = vertices.Max(v => MathF.Acos(Math.Clamp(Vector3.Dot(center, Vector3.Normalize(Vector3.Transform(v.Position, world))), -1, 1))) * 180 / MathF.PI;
        return new(screen, _device.CreateBuffer(vertices, BindFlags.VertexBuffer, ResourceUsage.Immutable), world, center, radius);
    }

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
        context.PSSetSampler(0, _smooth);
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
        _vs.Dispose(); _ps.Dispose(); _layout.Dispose(); _constants.Dispose(); _smooth.Dispose(); _blend.Dispose(); _raster.Dispose();
    }
}
