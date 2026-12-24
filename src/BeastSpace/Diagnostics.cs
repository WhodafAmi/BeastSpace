using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;

namespace BeastSpace;

/// <summary>Отчёт о системе и проверка всей цепочки без интерфейса (ключ --check).</summary>
public static class Diagnostics
{
    public static string Report(Session session)
    {
        var t = new StringBuilder();
        t.AppendLine($"BeastSpace {typeof(Diagnostics).Assembly.GetName().Version?.ToString(3)} · {Environment.OSVersion.VersionString} · администратор: {(VirtualDisplayDriver.IsAdministrator ? "да" : "нет")}");
        t.AppendLine($"Драйвер мониторов: {VirtualDisplayDriver.State}");
        t.AppendLine("Дисплеи:");
        foreach (var d in Session.Displays())
            t.AppendLine($"  {d.Title} · позиция {d.X},{d.Y} · {d.AdapterName}{(d.Primary ? " · основной" : "")}{(d.IsVirtual ? " · виртуальный" : "")}{(d.IsGlasses ? " · ОЧКИ" : "")}{(d.CloneCount > 1 ? " · дублируется" : "")}");
        var hid = GlassesDevice.EnumerateHid();
        t.AppendLine($"USB VITURE: {(hid.Count == 0 ? "не найдено" : string.Join(", ", hid.Select(h => $"35CA:{h.ProductId:X4}")))}");
        if (session.Bridge is { } b) t.AppendLine($"Мост: {b.Remote}, {(b.Display is { } bd ? $"{bd.Width}×{bd.Height}@{bd.Hz}" : "дисплея нет")}, показ {b.State?.Fps:F0} кадр/с");
        if (session.Host is { } host) t.AppendLine($"Раздача очков: {host.Status}{(host.Viewer?.Stats is { } v ? $", показ {v.Fps:F0} кадр/с, приходит {v.DecodedFps:F0}" : "")}");
        if (session.Glasses is { } g)
            t.AppendLine($"Датчики: {(g.ImuRunning ? $"{g.ImuRate:F0} Гц" : "остановлены")}, {g.Temperature:F1} °C, калибровка {(g.BiasReady ? "готова" : "идёт — положите очки неподвижно")}");
        if (session.Engine?.Stats is { } s)
            t.AppendLine($"Рендер{(s.LinkMs > 0 ? $" через мост, {s.LinkMs:F0} мс до очков" : "")}: {s.Width}×{s.Height}{(s.Stereo ? " стерео" : "")}, {s.Fps:F0} кадр/с, {s.CpuMs:F2} мс на кадр\nЗахват: {s.Captures}");
        return t.ToString();
    }

    public static void SavePng(FrameImage image, string path)
    {
        var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgr32, null, image.Pixels, image.Width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>Непрерывно меняющаяся картинка на мониторе: нагрузка для измерения частоты кадров.</summary>
    private static void Animate(DisplayInfo display)
    {
        var bar = new System.Windows.Shapes.Rectangle { Width = 200, Height = 600, Fill = Brushes.OrangeRed };
        var canvas = new System.Windows.Controls.Canvas { Background = Brushes.DarkSlateBlue, Children = { bar } };
        var window = new System.Windows.Window { WindowStyle = System.Windows.WindowStyle.None, ShowActivated = false, Width = 1000, Height = 700, Content = canvas, Left = 0, Top = 0 };
        window.SourceInitialized += (_, _) => SetWindowPos(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0, display.X + 200, display.Y + 100, 1000, 700, 0x14);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        CompositionTarget.Rendering += (_, _) => System.Windows.Controls.Canvas.SetLeft(bar, clock.ElapsedMilliseconds / 2 % 800);
        window.Show();
    }

    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);

    /// <summary>
    /// --check папка [--layout id] [--physical] [--uninstall]: запускает предпросмотр, сохраняет кадр и отчёт.
    /// С --physical показывает настоящие мониторы, драйвер не нужен.
    /// </summary>
    public static async Task<int> CheckAsync(string[] args)
    {
        string folder = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(folder);
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var config = AppConfig.CreateDefault();
        var ws = config.Active;
        ws.Screens = Layouts.Build(Option("--layout") ?? "three", 60);
        if (Option("--zoom") is { } zoom) ws.Zoom = double.Parse(zoom, System.Globalization.CultureInfo.InvariantCulture);
        if (args.Contains("--physical"))
        {
            var displays = Session.Displays().Where(d => !d.IsVirtual).ToList();
            ws.Screens = ws.Screens.Take(displays.Count).ToList();
            for (int i = 0; i < ws.Screens.Count; i++) { ws.Screens[i].Source = ScreenSource.Physical; ws.Screens[i].SourceName = displays[i].DeviceName; }
        }
        config.CompatibleCapture = args.Contains("--wgc");
        VirtualDisplayDriver.TestFallbacks = args.Contains("--fallbacks");
        config.VirtualGpu = Option("--gpu") ?? "";
        if (args.Contains("--fake-glasses")) ws.Screens.Add(new ScreenConfig { Name = "Очки", Width = 3840, Height = 1200, Yaw = 90 });
        if (Option("--window") is { } title) ws.Screens = [new ScreenConfig { Source = ScreenSource.Window, SourceName = title }];
        if (Option("--bridge") is { } code) { config.Bridge.UseRemote = true; config.Bridge.Code = code; config.Bridge.BitrateMbps = int.Parse(Option("--mbps") ?? "120"); }
        if (args.Contains("--stereo")) ws.Stereo = StereoMode.SideBySide;
        using var session = new Session(config);
        try
        {
            await session.StartAsync(preview: !config.Bridge.UseRemote);
            if (args.Contains("--animate")) Animate(Session.Displays().First(d => d.IsVirtual));
            if (args.Contains("--no-virtual-capture"))
            {
                var scene = session.BuildScene(null);
                var physical = Session.Displays().First(d => d.Primary);
                session.Engine!.SetScene(scene with { Screens = [new(new ScreenConfig { Width = physical.Width, Height = physical.Height }, physical.DeviceName, 0)] });
            }
            int seconds = int.Parse(Option("--seconds") ?? "3");
            for (int i = 0; i < seconds; i++)
            {
                await Task.Delay(1000);
                if (config.Bridge.UseRemote) await session.TickAsync();
                Log.Info($"Проверка {i + 1} с: {session.Engine?.Stats}");
            }
            if (session.Engine is null) throw new InvalidOperationException(session.Status);
            SavePng(await session.Engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "frame.png"));
            await File.WriteAllTextAsync(Path.Combine(folder, "report.txt"), Report(session));
            await File.WriteAllTextAsync(Path.Combine(folder, "log-link.txt"), LogSender.BuildLink(Report(session), LogSender.ReadLog()));
            if (args.Contains("--fake-glasses"))
            {
                // Роль очков играет последний виртуальный монитор: проверяем полноэкранное стерео без железа.
                var glasses = Session.Displays().Last(d => d is { IsVirtual: true, Width: 3840, Height: 1200 });
                var scene = session.BuildScene(null);
                using var engine = new RenderEngine(glasses, scene with { Stereo = true, Screens = scene.Screens.Where(s => s.Display != glasses.DeviceName).ToList() }, () => default);
                await Task.Delay(2500);
                Log.Info($"Проверка стерео: {engine.Stats}");
                SavePng(await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "stereo.png"));
            }
            await session.StopAsync();
            return 0;
        }
        catch (Exception e)
        {
            Log.Error("Проверка", e);
            await File.WriteAllTextAsync(Path.Combine(folder, "report.txt"), $"ОШИБКА: {e}\n\n{Report(session)}");
            return 1;
        }
        finally { if (args.Contains("--uninstall")) VirtualDisplayDriver.Uninstall(); }
    }

    /// <summary>
    /// --check-host папка [--seconds N] [--still] [--size ШxВ] [--delay мс] [--secret код] [--unblock]: раздаёт поддельные очки, которые крутят головой, и показывает поток в окне.
    /// Вторая копия с --check --bridge код проверяет весь мост без железа.
    /// </summary>
    public static async Task<int> CheckHostAsync(string[] args)
    {
        string folder = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(folder);
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        int[] size = (Option("--size") ?? "1920x1200").Split('x').Select(int.Parse).ToArray();
        BridgeViewer.TestDelayMs = int.Parse(Option("--delay") ?? "0");
        using var glasses = new FakeGlasses(args.Contains("--still"));
        string primary = Session.Displays().First(d => d.Primary).DeviceName;
        var display = new DisplayInfo(primary, "Поддельные очки", "", 0, 0, size[0], size[1], 120, false, false, 1);
        using var host = new BridgeHost(new BridgeConfig { Port = 47811, ShareSecret = Option("--secret") ?? "" }, () => glasses, () => display, windowed: true);
        if (args.Contains("--unblock")) { Firewall.Unblock(); host.CheckFirewall(); }
        await File.WriteAllTextAsync(Path.Combine(folder, "code.txt"), host.Code);
        var report = new StringBuilder();
        int shot = 0;
        for (int i = 0; i < int.Parse(Option("--seconds") ?? "20"); i++)
        {
            await Task.Delay(1000);
            if (host.Viewer is not { } viewer) continue;
            report.AppendLine($"{i}: {viewer.Stats} {host.Client}");
            if (viewer.Stats is not { Decoded: > 60 } || shot >= 6) continue;
            try
            {
                SavePng(await viewer.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(3)), Path.Combine(folder, $"host-{shot}.png"));
                var (m, h) = viewer.SnapshotPose;
                await File.WriteAllTextAsync(Path.Combine(folder, $"host-{shot++}.txt"), FormattableString.Invariant($"{h.X} {h.Y} {h.Z} {h.W} {m.TanX} {m.TanY} {m.Head.X} {m.Head.Y} {m.Head.Z} {m.Head.W}"));
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { report.AppendLine($"снимок: {e.Message}"); }
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "report.txt"), report.ToString());
        return 0;
    }

    /// <summary>--update [аргументы]: обновляется без интерфейса и, если задано, запускает новую версию с этими аргументами.</summary>
    public static async Task<int> UpdateAsync(string[] next)
    {
        try
        {
            if (await Updater.CheckAsync() is not { } update) { Log.Info("Обновлений нет."); return 0; }
            await Updater.InstallAsync(update, _ => { });
            if (next.Length > 0) Updater.Restart(next);
            return 0;
        }
        catch (InvalidOperationException e) { Log.Error("Обновление", e); return 1; }
    }

    /// <summary>Очки без железа: плавно качают головой и отвечают на команды.</summary>
    private sealed class FakeGlasses(bool still) : GlassesLink
    {
        private readonly Dictionary<ushort, byte> _values = new() { [0x142] = 0x36, [0x122] = 5, [0x201] = 7, [0x330] = 3 };
        public override int ProductId => 0x1201;
        public override double ImuRate => 500;
        public override bool ImuRunning => true;
        public override float Temperature => 36.6f;
        public override bool BiasReady => true;
        public override Vector3 GyroBias => default;

        private Quaternion At(double t) => still ? Quaternion.Identity : Quaternion.CreateFromYawPitchRoll((float)(0.26 * Math.Sin(t * 3)), (float)(0.09 * Math.Sin(t * 2.1)), (float)(0.05 * Math.Sin(t * 1.3)));

        public override HeadPose Pose
        {
            get
            {
                // Как у настоящих датчиков: новое значение 500 раз в секунду.
                long step = Stopwatch.Frequency / 500, ticks = Stopwatch.GetTimestamp() / step * step;
                double t = ticks / (double)Stopwatch.Frequency;
                Quaternion a = At(t), d = Quaternion.Conjugate(a) * At(t + 0.001);
                return new HeadPose(a, new Vector3(d.X, d.Y, d.Z) * 2000 * Math.Sign(d.W), ticks, true);
            }
        }

        public override Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800)
        {
            if (id >= 0x3000) return Task.FromResult<VitureFrame?>(new VitureFrame((ushort)(id + VitureProtocol.ReplyOffset), [0, _values.GetValueOrDefault((ushort)(id - 0x3000))]));
            if (payload.Length > 0) _values[id] = payload[0];
            return Task.FromResult<VitureFrame?>(new VitureFrame((ushort)(id + VitureProtocol.ReplyOffset), [0]));
        }
        public override Task<bool> StartImuAsync(int rateCode) => Task.FromResult(true);
        public override void Recalibrate() { }
        public override void Dispose() { }
    }
}
