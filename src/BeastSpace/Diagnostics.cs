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
    /// <summary>Очень тихий тон (−50 дБ) на указанное устройство: для проверки захвата.</summary>
    public static Task PlayToneAsync(string device, int ms) => Task.Run(() =>
    {
        using var player = new Wasapi.Player(device);
        var tone = new short[AudioMix.Chunk];
        for (int i = 0; i < tone.Length; i += 2) tone[i] = tone[i + 1] = (short)(100 * Math.Sin(2 * Math.PI * 500 * (i / 2) / AudioMix.Rate));
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; Thread.Sleep(10)) player.Play(tone, tone.Length);
    });

    /// <summary>
    /// Проверка захвата звука неслышным тоном на устройстве, в которое сейчас никто не играет: доходит ли он из этого
    /// и из другого процесса и остаётся ли при выключенной программе или устройстве.
    /// </summary>
    public static Task<int> CheckAudioAsync(string report) => Task.Run(async () =>
    {
        var t = new StringBuilder();
        int code = 1;
        try
        {
            string usual = Wasapi.DefaultOutput();
            var outputs = Wasapi.Outputs();
            foreach (var o in outputs) t.AppendLine($"Вывод: {o.Name}{(o.Id == usual ? " (по умолчанию)" : "")}");
            var spare = outputs.LastOrDefault(o => o.Id != usual && !Wasapi.IsMuted(o.Id)) ?? throw new InvalidOperationException("Нет свободного устройства вывода.");
            t.AppendLine($"Проверяю на: {spare.Name}");
            double Level(uint process, bool everythingElse)
            {
                using var capture = new Wasapi.Capture(process, everythingElse);
                double sum = 0;
                long count = 0;
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 700; capture.Ready.WaitOne(10))
                    capture.Read(s => { if (clock.ElapsedMilliseconds < 200) return; foreach (short v in s) sum += (double)v * v; count += s.Length; });
                return count == 0 ? 0 : Math.Sqrt(sum / count);
            }
            uint me = (uint)Environment.ProcessId;
            var tone = PlayToneAsync(spare.Id, 4000);
            await Task.Delay(300);
            double own = Level(me, false);
            Wasapi.MuteProcess(me, true);
            double programMuted = Level(me, false);
            Wasapi.MuteProcess(me, false);
            double deviceMuted;
            Wasapi.Mute(spare.Id, true);
            try { deviceMuted = Level(me, false); }
            finally { Wasapi.Mute(spare.Id, false); }
            await tone;
            using var child = Process.Start(Environment.ProcessPath!, ["--play-tone", spare.Id, "3000"]);
            await Task.Delay(1200);
            double other = Level((uint)child.Id, false);
            bool listed = Wasapi.SoundingProcesses().Contains((uint)child.Id);
            await child.WaitForExitAsync();
            t.AppendLine($"Свой тон: {own:F1}; программа выключена в микшере: {programMuted:F1}; устройство без звука: {deviceMuted:F1}; другой процесс: {other:F1}, виден в списке: {listed}");
            code = own > 30 && other > 30 && listed ? 0 : 1;
            // Передача целиком: колонки на пару секунд замолкают и обязаны включиться обратно.
            bool before = Wasapi.IsMuted(usual);
            string noted = "?";
            var config = new AudioConfig { Mode = AudioMode.All, Output = spare.Id, Silence = true };
            var router = new AudioRouter(config, null, d => noted = d);
            await Task.Delay(1500);
            string status = router.Status;
            bool during = Wasapi.IsMuted(usual);
            router.Dispose();
            bool after = Wasapi.IsMuted(usual);
            config.Output = usual;
            var echo = new AudioRouter(config, null, _ => { });
            await Task.Delay(500);
            t.AppendLine($"Колонки выключены: до {before}, во время {during}, после {after}, запомнено «{noted}». {status} | То же устройство: {echo.Status}");
            echo.Dispose();
            if (!during || after != before || noted.Length > 0) code = 1;
        }
        catch (Exception e) { t.AppendLine(e.ToString()); }
        File.WriteAllText(report, t.ToString());
        return code;
    });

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
        // Имена компьютеров сюда не попадают: отчёт публикуется.
        if (session.Network is { } network) t.AppendLine($"В сети: {(network.Devices.Count == 0 ? "никого" : string.Join("; ", network.Devices.Select(d => $"{string.Join(", ", d.Addresses)} версия {d.Version}{(d.Laptop ? ", ноутбук" : "")}{(d.Glasses ? ", очки" : "")}{(d.Busy ? ", занят" : "")}")))}");
        if (session.Host is { } host) t.AppendLine($"Приём подключений: порт {host.Port}, {host.Status}{(host.Obstacle.Length > 0 ? $", помеха: {host.Obstacle}" : "")}{(host.Viewer?.Stats is { } v ? $", показ {v.Fps:F0} кадр/с, приходит {v.DecodedFps:F0}" : "")}");
        if (session.Glasses is { } g)
            t.AppendLine($"Датчики: {(g.ImuRunning ? $"{g.ImuRate:F0} Гц" : "остановлены")}, {g.Temperature:F1} °C, калибровка {(g.BiasReady ? "готова" : "нужна — положите очки на стол на 5 секунд")}");
        if (session.Engine?.Stats is { } s)
            t.AppendLine($"Рендер{(s.LinkMs > 0 ? $" через мост, {s.LinkMs:F0} мс до очков" : "")}: {s.Width}×{s.Height}{(s.Stereo ? " стерео" : "")}, {s.Fps:F0} кадр/с (нарисовано {s.DrawnFps:F0}), {s.CpuMs:F2} мс на кадр\nЗахват: {s.Captures}");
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

    /// <summary>Мелкий текст в середине монитора: по нему видно чёткость.</summary>
    private static void ShowText(DisplayInfo display)
    {
        var panel = new System.Windows.Controls.StackPanel { Background = Brushes.White };
        foreach (int size in new[] { 11, 12, 14, 16, 20 })
            panel.Children.Add(new System.Windows.Controls.TextBlock { FontSize = size, Foreground = Brushes.Black, Margin = new(8, 2, 8, 2), Text = $"{size} пкс: Съешь же ещё этих мягких французских булок. The quick brown fox 0123456789 {{}}[]();" });
        // Тонкие линии выдают лесенку раньше букв.
        for (int i = 0; i < 3; i++) panel.Children.Add(new System.Windows.Shapes.Rectangle { Height = 1, Fill = Brushes.Black, Margin = new(8, 8, 8, 0) });
        int scale = DisplayManager.GetScale(display.DeviceName), w = 900 * scale / 100, h = 300 * scale / 100;
        var window = new System.Windows.Window { WindowStyle = System.Windows.WindowStyle.None, ShowActivated = false, Topmost = true, Width = 900, Height = 300, Content = panel };
        window.SourceInitialized += (_, _) => SetWindowPos(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0, display.X + (display.Width - w) / 2, display.Y + (display.Height - h) / 2, w, h, 0x14);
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
        if (args.Contains("--host")) Layouts.AddHost(ws.Screens, DesktopPlan.HostScreens(Session.Displays(), null), ws.Surface, ws.FovDiagonal);
        config.CompatibleCapture = args.Contains("--wgc");
        VirtualDisplayDriver.TestFallbacks = args.Contains("--fallbacks");
        config.VirtualGpu = Option("--gpu") ?? "";
        if (args.Contains("--fake-glasses")) ws.Screens.Add(new ScreenConfig { Name = "Очки", Width = args.Contains("--stereo") ? 3840 : 1920, Height = 1200, Hz = 120, Yaw = 90, HeadLocked = true });
        if (Option("--window") is { } title) ws.Screens = [new ScreenConfig { Source = ScreenSource.Window, SourceName = title }];
        if (Option("--bridge") is { } code) { config.Bridge.UseRemote = true; config.Bridge.Select(BridgeCode.Parse(code)!.ToPeer()); config.Bridge.BitrateMbps = int.Parse(Option("--mbps") ?? "120"); }
        if (args.Contains("--stereo")) ws.Stereo = StereoMode.SideBySide;
        if (Option("--density") is { } density) ws.Density = double.Parse(density, System.Globalization.CultureInfo.InvariantCulture);
        using var session = new Session(config);
        // --pose курс,наклон,крен: голова застыла чуть криво, как в жизни. На ровной картинке лесенки не видно.
        if (Option("--pose")?.Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture) * MathF.PI / 180).ToArray() is [var yaw, var pitch, var roll])
            session.TestPose = new HeadPose(System.Numerics.Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll), default, System.Diagnostics.Stopwatch.GetTimestamp(), true);
        try
        {
            if (Option("--find") is { } name) await FindAsync(session, name, folder);
            if (args.Contains("--gift")) await ReceiveGiftAsync(session, folder);
            if (args.Contains("--only-find")) { await WatchAsync(session, "ищущий", 9); return 0; }
            if (Option("--reconnect") is not null) await ReconnectAsync(session);
            await session.StartAsync(preview: !config.Bridge.UseRemote);
            if (args.Contains("--text")) ShowText(VirtualDisplayDriver.DisplayOf(ws.VirtualScreens.First(), Session.Displays())!);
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
                if (config.Bridge.UseRemote || args.Contains("--change")) await session.TickAsync();
                Log.Info($"Проверка {i + 1} с: {session.Engine?.Stats}");
            }
            if (Option("--shared") is { } shared) { await SharedAsync(session, shared); return 0; }
            if (args.Contains("--change")) await CheckChangeAsync(session);
            if (args.Contains("--gaze")) await CheckGazeAsync(session);
            if (args.Contains("--hint")) { session.Engine!.ShowHint(UI.HintImage.Draw("Курсор ведёт взгляд\nL+ левая · L− правая · R+ зажать · R− палец"), 10); await Task.Delay(300); }
            if (session.Engine is null) throw new InvalidOperationException(session.Status);
            SavePng(await session.Engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "frame.png"));
            await File.WriteAllTextAsync(Path.Combine(folder, "report.txt"), Report(session));
            await File.WriteAllTextAsync(Path.Combine(folder, "log-link.txt"), LogSender.BuildLink(Report(session), LogSender.ReadLog()));
            if (args.Contains("--fake-glasses"))
            {
                // Роль очков играет последний виртуальный монитор: проверяем полноэкранное стерео без железа.
                bool stereo = args.Contains("--stereo"), turning = false;
                var glasses = VirtualDisplayDriver.DisplayOf(ws.Screens.First(s => s.Name == "Очки"), Session.Displays())!;
                ws.TearGuard = !args.Contains("--direct");
                ws.HalfRate = args.Contains("--half");
                var fake = new FakeGlasses(false);
                var scene = session.BuildScene(null);
                // Один дисплей нельзя захватывать дважды из одной программы.
                session.Engine.SetScene(scene with { Screens = [] });
                await Task.Delay(300);
                using var engine = new RenderEngine(glasses, scene with { Stereo = stereo, Screens = scene.Screens.Where(s => s.Display != glasses.DeviceName).ToList() },
                    () => turning ? fake.Pose : new HeadPose(Quaternion.CreateFromYawPitchRoll(0.0571f, 0.0213f, 0), default, Stopwatch.GetTimestamp(), true));
                await Task.Delay(500);
                engine.Recenter();
                await Task.Delay(1500);
                Log.Info($"Проверка очков, голова неподвижна: {engine.Stats}");
                SavePng(await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "glasses.png"));
                turning = true;
                await Task.Delay(2500);
                Log.Info($"Проверка очков, голова движется: {engine.Stats}");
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
    /// Управление взглядом без очков: поддельные сообщения кнопок и взгляд в середину первого монитора, где открыто наше окно.
    /// Чужие окна нажатий не получают, курсор возвращается на место.
    /// </summary>
    private static async Task CheckGazeAsync(Session session)
    {
        var seen = new List<string>();
        // После --change прямо впереди экрана может уже не быть: смотрим на первый из оставшихся.
        var screen = session.Workspace.VirtualScreens.First();
        session.TestPose = new HeadPose(System.Numerics.Quaternion.CreateFromYawPitchRoll((float)(-screen.Yaw * Math.PI / 180), (float)(screen.Pitch * Math.PI / 180), 0), default, System.Diagnostics.Stopwatch.GetTimestamp(), true);
        var display = VirtualDisplayDriver.DisplayOf(screen, Session.Displays())!;
        var window = new System.Windows.Window { WindowStyle = System.Windows.WindowStyle.None, ShowActivated = false, Topmost = true, Width = 1200, Height = 800, Background = Brushes.DarkGreen };
        window.SourceInitialized += (_, _) => SetWindowPos(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0, display.X + display.Width / 5, display.Y + display.Height / 5, display.Width * 3 / 5, display.Height * 3 / 5, 0x14);
        window.MouseDown += (_, e) => seen.Add($"{e.ChangedButton}-вниз");
        window.MouseUp += (_, e) => seen.Add($"{e.ChangedButton}-вверх");
        window.TouchDown += (_, e) => { seen.Add("палец-вниз"); e.Handled = true; };
        window.TouchUp += (_, e) => { seen.Add("палец-вверх"); e.Handled = true; };
        window.Show();
        await Task.Delay(400);
        var back = Cursor();
        var gaze = session.Gaze;
        bool savedButtons = session.Config.Gaze.Buttons;
        session.Config.Gaze.Buttons = true;
        async Task Report(ushort id, int value) { gaze.OnReport(id, value); await Task.Delay(350); }
        try
        {
            await Report(VitureProtocol.ReportDof, 1);
            if (gaze.Mode != GazeMode.Off) throw new InvalidOperationException("R1 включил курсор");
            gaze.Toggle(GazeMode.Cursor);
            seen.Add($"режим {gaze.Mode}");
            // Первое сообщение задаёт исходный уровень: настоящие очки читаются при входе в режим.
            await Report(VitureProtocol.ReportBrightness, 5);
            await Report(VitureProtocol.ReportFilm, 4);
            var now = Cursor();
            GetWindowRect(new System.Windows.Interop.WindowInteropHelper(window).Handle, out var area);
            // Нажатия настоящие: мимо своего окна не щёлкаем, там может быть работа пользователя.
            if (now.X < area.Left || now.X >= area.Right || now.Y < area.Top || now.Y >= area.Bottom) { seen.Add($"КУРСОР МИМО {now}, окно {area}, дальше не проверяю"); return; }
            seen.Add("курсор на экране");
            await Report(VitureProtocol.ReportBrightness, 6);
            await Report(VitureProtocol.ReportBrightness, 4);
            await Report(VitureProtocol.ReportFilm, 5);
            await Report(VitureProtocol.ReportFilm, 5);
            await Report(VitureProtocol.ReportFilm, 3);
            await Report(VitureProtocol.ReportFilm, 3);
            gaze.Toggle(GazeMode.Move);
            seen.Add($"режим {gaze.Mode}");
            await Report(VitureProtocol.ReportBrightness, 6);
            seen.Add(gaze.Grabbing ? "экран взят" : "ЭКРАН НЕ ВЗЯТ");
            await Report(VitureProtocol.ReportBrightness, 6);
            seen.Add(gaze.Grabbing ? "ЭКРАН НЕ ОТПУЩЕН" : "экран поставлен");
            gaze.Toggle(GazeMode.Move);
            seen.Add($"режим {gaze.Mode}");
        }
        finally { gaze.Stop(); session.Config.Gaze.Buttons = savedButtons; window.Close(); SetCursorPos(back.X, back.Y); Log.Info($"Проверка взгляда: {string.Join(", ", seen)}"); }
    }

    private struct POINT { public int X, Y; public override readonly string ToString() => $"{X},{Y}"; }
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    private record struct RECT(int Left, int Top, int Right, int Bottom);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    private static POINT Cursor() { GetCursorPos(out var p); return p; }

    /// <summary>Меняет число мониторов на ходу: остальные обязаны продолжать работать, окна на них — оставаться на месте.</summary>
    private static async Task CheckChangeAsync(Session session)
    {
        var ws = session.Workspace;
        async Task Step(string what)
        {
            var kept = ws.VirtualScreens.Select(s => (s, Display: VirtualDisplayDriver.DisplayOf(s, Session.Displays())?.DevicePath)).Where(x => x.Display is not null).ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await session.ApplyMonitorsAsync();
            long took = clock.ElapsedMilliseconds;
            for (int i = 0; i < 3; i++) { await Task.Delay(700); await session.TickAsync(); }
            var displays = Session.Displays();
            int moved = kept.Count(k => ws.Screens.Contains(k.s) && VirtualDisplayDriver.DisplayOf(k.s, displays)?.DevicePath != k.Display);
            Log.Info($"Проверка «{what}»: {took} мс, мониторов {displays.Count(d => d.IsVirtual)} из {ws.VirtualScreens.Count()}, сменили устройство {moved}, захват: {session.Engine?.Stats?.Captures}");
        }
        ScreenConfig Extra(int w, int h) { var s = new ScreenConfig { Name = $"Новый {w}", Width = w, Height = h, Yaw = 60, Pitch = 20 }; s.SetPixelPerfect(58); SpaceLayout.Resolve(s, ws.Screens, ws.Surface); ws.Screens.Add(s); return s; }
        Extra(1920, 1200);
        await Step("добавлен обычный");
        ws.Screens.Remove(ws.VirtualScreens.First());
        await Step("удалён первый");
        Extra(2222, 1112);
        await Step("добавлен с новым режимом");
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
        var bridge = new BridgeConfig { Port = 47811, ShareSecret = Option("--secret") ?? "", Name = Option("--name") ?? "Проверка" };
        bridge.Normalize();
        using var host = new BridgeHost(bridge, new CheckOwner(folder, args.Contains("--refuse")), () => glasses, new WindowsHost(() => display, windowed: true));
        using var network = new Discovery(() => new BridgeBeacon(BridgeBeacon.AppName, BridgeConfig.Protocol, bridge.Id, BridgeHost.DisplayName(bridge), Updater.Current.ToString(3), args.Contains("--blocked") ? 9 : host.Port, true, host.Client is not null, true, false));
        // --blocked: входящие будто закрыты, остаётся только подключаться самому. --give ИМЯ: отдать очки без просьбы.
        string? give = Option("--give");
        int offering = 0;
        async Task Offer(BridgeDevice d, bool mine)
        {
            if (host.ClientId == d.Id || Interlocked.Exchange(ref offering, 1) == 1) return;
            try { await host.OfferAsync(d, mine, digits => File.WriteAllText(Path.Combine(folder, "digits.txt"), digits), CancellationToken.None); Log.Info("Проверка: очки отданы."); }
            catch (Exception e) when (BridgeConnection.IsLinkError(e)) { Log.Warn($"Проверка: очки не отданы: {e.Message}"); await Task.Delay(2000); }
            finally { Volatile.Write(ref offering, 0); }
        }
        network.Called += d => _ = Offer(d, false);
        network.Changed += () => { if (give is not null && network.Devices.FirstOrDefault(d => d.Name == give) is { } d) { give = null; _ = Offer(d, true); } };
        if (args.Contains("--unblock")) { Firewall.Unblock(); host.CheckFirewall(); }
        await File.WriteAllTextAsync(Path.Combine(folder, "code.txt"), host.Code);
        var report = new StringBuilder();
        int shot = 0;
        for (int i = 0; i < int.Parse(Option("--seconds") ?? "20"); i++)
        {
            await Task.Delay(1000);
            if (host.Viewer is not BridgeViewer viewer) continue;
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
        Firewall.Remove();
        return 0;
    }

    /// <summary>Отвечает на просьбы вместо человека и записывает цифры, чтобы их можно было сравнить с другой стороной.</summary>
    internal sealed class CheckOwner(string folder, bool refuse) : IBridgeOwner
    {
        public async Task<bool> ConfirmAsync(PairRequest request, CancellationToken cancel)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "digits.txt"), request.Digits, cancel);
            return !refuse;
        }
        public Task<bool> GiveGlassesAsync(bool insist) => Task.FromResult(true);
        public void SettingsChanged() { }
        public BridgeWish? WishFor(string id) => null;
        public bool CanReceive => false;
        public void Received(BridgePeer peer, BridgeConnection link) => link.Dispose();
        public void Refused(string id, BridgeAnswer answer) { }
    }

    /// <summary>--gift: ждёт, пока другой компьютер сам отдаст очки.</summary>
    private static async Task ReceiveGiftAsync(Session session, string folder)
    {
        session.Config.Bridge.Name = "Принимающий";
        session.Confirm = async (request, cancel) => { await File.WriteAllTextAsync(Path.Combine(folder, "digits.txt"), $"{request.Digits} {request.Offer}", cancel); return true; };
        await session.StartNetworkAsync();
        for (int i = 0; i < 100 && session.Bridge is null; i++) { await Task.Delay(100); await session.TickAsync(); }
        Log.Info($"Проверка: очки получены {session.Bridge is not null}, источник другой {session.Config.Bridge.UseRemote}.");
    }

    /// <summary>--shared ИМЯ: программа, у которой просят очки, пока она сама ими занята. Через три секунды после передачи забирает их обратно.</summary>
    private static async Task SharedAsync(Session session, string name)
    {
        session.Config.Bridge.Name = name;
        session.Confirm = (_, _) => Task.FromResult(true);
        await session.StartNetworkAsync();
        Log.Info($"Проверка: отдающий готов, вывод идёт {session.Active}.");
        for (int i = 0; i < 150 && session.Host!.Client is null; i++) await Task.Delay(100);
        Log.Info($"Проверка: очки просит {session.Host!.Client}, вывод идёт {session.Active}.");
        await Task.Delay(3000);
        session.Host.Release();
        await WatchAsync(session, "отдающий", 9);
    }

    /// <summary>--reconnect 1: связь оборвалась, и программа восстанавливает её сама, без человека.</summary>
    private static async Task ReconnectAsync(Session session)
    {
        session.Bridge!.Dispose();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(100);
        while (session.Bridge is null or { Closed: true } && clock.Elapsed < TimeSpan.FromSeconds(25)) { await session.TickAsync(); await Task.Delay(200); }
        Log.Info($"Проверка: связь восстановлена {session.Bridge is { Closed: false }} за {clock.ElapsedMilliseconds} мс. {session.BridgeError}");
    }

    private static async Task WatchAsync(Session session, string who, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            await session.TickAsync();
            Log.Info($"Проверка, {who}: связь {session.Bridge is not null}, клиент {session.Host?.Client ?? "нет"}. {session.BridgeError}");
            await Task.Delay(1000);
        }
    }

    /// <summary>--find ИМЯ: ждёт компьютер в списке, знакомится и подключается, как по кнопке. Потом то же второй раз — уже без вопроса.</summary>
    private static async Task FindAsync(Session session, string name, string folder)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await session.StartNetworkAsync();
        Log.Info($"Проверка: сеть готова за {clock.ElapsedMilliseconds} мс.");
        BridgeDevice? device = null;
        while ((device = session.Network!.Devices.FirstOrDefault(d => d.Name == name)) is null && clock.Elapsed < TimeSpan.FromSeconds(12)) await Task.Delay(50);
        if (device is null) throw new InvalidOperationException("Компьютер в сети не найден.");
        Log.Info($"Проверка: найден за {clock.ElapsedMilliseconds} мс, адресов {device.Addresses.Count}, порт {device.Port}, ноутбук {device.Laptop}, очки {device.Glasses}.");
        int asked = 0;
        for (int i = 0; i < 2; i++)
        {
            clock.Restart();
            await session.ConnectToAsync(device, digits => { asked++; File.WriteAllText(Path.Combine(folder, "digits.txt"), digits); }, CancellationToken.None);
            Log.Info($"Проверка: подключение {i + 1} за {clock.ElapsedMilliseconds} мс, вопросов {asked}, связь {session.Bridge is { Closed: false }}.");
        }
    }

    /// <summary>--check-send папка: доходит ли длинная ссылка до программы, запущенной через рабочий стол, и лишена ли та прав администратора. Браузер не открывается.</summary>
    public static async Task<int> CheckSendAsync(string folder)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        var sender = new LogSender("Проверка", LogSender.ReadLog());
        string result = Path.Combine(folder, "sent.txt"), script = Path.Combine(folder, "sent.cmd");
        File.Delete(result);
        await File.WriteAllTextAsync(script, $"@>\"{folder}\\arg.txt\" echo %1\r\n@whoami /groups | find \"S-1-16-\" > \"{result}\"\r\n");
        LogSender.ShellOpen(script, $"\"{sender.Link}\"");
        for (int i = 0; i < 50 && !File.Exists(result); i++) await Task.Delay(100);
        await Task.Delay(300);
        await File.WriteAllTextAsync(Path.Combine(folder, "report.txt"), $"Браузер: {LogSender.Browser()}\nСсылка: {sender.Link.Length}, дошло: {(File.Exists(Path.Combine(folder, "arg.txt")) ? (await File.ReadAllTextAsync(Path.Combine(folder, "arg.txt"))).Trim().Trim('"').Length : 0)}\nЗаявка на GitHub: {await sender.IsDeliveredAsync()}\nФайл: {sender.SaveFile()}\n{(File.Exists(result) ? await File.ReadAllTextAsync(result) : "не запустилось")}");
        return 0;
    }

    /// <summary>
    /// --glasses ФАЙЛ [коды режимов]: берёт очки с выбранного в настройках компьютера и пишет, что он о них сообщает.
    /// Картинку не выводит и мониторы не создаёт; настройки программы не меняет, видеорежим очков возвращает.
    /// </summary>
    public static async Task<int> GlassesAsync(string file, string[] modes)
    {
        using var session = new Session(ConfigStore.Load(Session.ConfigPath));
        var t = new StringBuilder();
        void Note(string line) { t.AppendLine(line); Log.Info($"Очки: {line}"); File.WriteAllText(file, t.ToString()); }
        string State() => session.Bridge?.State is { } s
            ? $"очки 0x{s.ProductId:X4}, дисплей {s.Width}×{s.Height}@{s.Hz}, поколение {s.Generation}, датчики {(s.ImuRunning ? "идут" : "стоят")}{(s.Error.Length > 0 ? $", ошибка: {s.Error}" : "")}"
            : "состояния нет";
        try
        {
            await session.StartNetworkAsync();
            await Task.Delay(5000);
            await session.UseRemoteAsync(true);
            for (int i = 0; i < 8; i++) { await Task.Delay(1000); await session.TickAsync(); }
            Note($"Связь: {(session.Bridge is null ? "нет. " + session.BridgeError : "есть")}. {State()}");
            if (session.Glasses is not { } g) return 1;
            int original = await g.GetAsync(VitureProtocol.GetNativeDisplayMode);
            Note($"Видеорежим 0x{original:X2}, свой режим {await g.GetAsync(VitureProtocol.GetNativeMode)}, DoF {await g.GetAsync(VitureProtocol.GetDof)}.");
            int dof = await g.GetAsync(VitureProtocol.GetDof);
            // Как при запуске вывода: встроенное слежение выключено.
            if (modes.Length > 0) await g.SetAsync(VitureProtocol.SetDof, 0);
            foreach (byte mode in modes.Select(m => Convert.ToByte(m, 16)))
            {
                await g.SetAsync(VitureProtocol.SetNativeDisplayMode, mode);
                await Task.Delay(10_000);
                Note($"Режим 0x{mode:X2} → читается 0x{await g.GetAsync(VitureProtocol.GetNativeDisplayMode):X2}. {State()}");
            }
            if (modes.Length > 0 && original > 0) await g.SetAsync(VitureProtocol.SetNativeDisplayMode, (byte)original);
            if (modes.Length > 0 && dof >= 0) await g.SetAsync(VitureProtocol.SetDof, (byte)dof);
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException) { Note($"Не вышло: {e.Message}"); return 1; }
    }

    /// <summary>
    /// --check-render ФАЙЛ: рендер настоящих экранов в окно за краем стола, по очереди с каждым режимом нагрузки.
    /// Виртуальные мониторы и настройки не трогает и фокус не забирает, поэтому годится, пока за компьютером работают.
    /// </summary>
    public static async Task<int> CheckRenderAsync(string file)
    {
        var host = Session.Displays().Where(d => d.IsHost).ToList();
        var ws = new Workspace { Screens = [.. host.Select((d, i) => new ScreenConfig { Source = ScreenSource.Physical, Name = $"Экран {i + 1}", SourceName = d.DeviceName, Width = d.Width, Height = d.Height, Yaw = (i - (host.Count - 1) / 2.0) * 45 })] };
        var screens = ws.Screens.Zip(host, (c, d) => new ResolvedScreen(c, d.DeviceName, 0, d)).ToList();
        var t = new StringBuilder();
        foreach (var preset in Enum.GetValues<LoadPreset>())
        {
            ws.Apply(preset);
            var offscreen = new DisplayInfo("CHECK", "", "", -30000, 100, 1280, 800, 120, false, false, 1);
            using var engine = new RenderEngine(offscreen, new Scene(ws.Clone(), screens, false), () => default);
            await Task.Delay(5000);
            var s = engine.Stats;
            t.AppendLine($"{preset}: кадров {s?.Fps:F0}/с, нарисовано {s?.DrawnFps:F0}/с, {s?.CpuMs:F1} мс; захват: {s?.Captures}");
        }
        await File.WriteAllTextAsync(file, t.ToString());
        return 0;
    }

    /// <summary>
    /// --check-look ПАПКА: кадры «как видно в очках» по настройкам пользователя, прямо и с поворотом к каждому экрану.
    /// Рисует в окно за краем стола, мониторы и настройки не трогает. Виртуальные мониторы берёт уже созданные, слева направо по курсу.
    /// </summary>
    public static async Task<int> CheckLookAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var config = ConfigStore.Load(Session.ConfigPath);
        var ws = config.Active;
        var displays = Session.Displays();
        var virtuals = new Queue<DisplayInfo>(displays.Where(d => d.IsVirtual).OrderBy(d => d.X));
        var screens = new List<ResolvedScreen>();
        foreach (var s in ws.Screens.Where(s => s.Enabled).OrderBy(s => s.Yaw))
        {
            var d = s.Source == ScreenSource.Virtual ? (virtuals.Count > 0 ? virtuals.Dequeue() : null) : s.Source == ScreenSource.Physical ? DesktopPlan.HostDisplay(displays, s.SourceName, null) : null;
            if (d is null) continue;
            (s.Width, s.Height) = (d.Width, d.Height);
            screens.Add(new(s, d.DeviceName, 0, d));
        }
        var pose = new HeadPose(System.Numerics.Quaternion.Identity, default, Stopwatch.GetTimestamp(), true);
        var target = new DisplayInfo("CHECK", "", "", -30000, 100, 1920, 1080, 120, false, false, 1);
        ws.HalfRate = false;
        ws.UnfocusedFps = 0;
        using var engine = new RenderEngine(target, new Scene(ws, screens, false), () => pose);
        var t = new StringBuilder();
        foreach (var (name, yaw, pitch) in screens.Select((s, i) => ($"screen{i + 1}", s.Config.Yaw, s.Config.Pitch)).Prepend(("front", 0.0, 0.0)))
        {
            pose = new HeadPose(System.Numerics.Quaternion.CreateFromYawPitchRoll((float)(-yaw * Math.PI / 180), (float)(pitch * Math.PI / 180), 0), default, Stopwatch.GetTimestamp(), true);
            await Task.Delay(900);
            SavePng(await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, $"{name}.png"));
            t.AppendLine($"{name}: курс {yaw}, высота {pitch}");
        }
        foreach (var s in screens)
            t.AppendLine($"{s.Config.Name}: {s.Area!.Width}×{s.Area.Height}, на {s.Config.Distance} м занимает {s.Config.AngularWidth:F0}° — это {s.Config.Width / s.Config.TexelsPerPixel(ws.FovDiagonal):F0} пикселей очков по ширине");
        await File.WriteAllTextAsync(Path.Combine(folder, "look.txt"), t.ToString());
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
    internal sealed class FakeGlasses(bool still) : GlassesLink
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
        public bool Held { get; private set; }
        public override Task HoldButtonsAsync(bool on) { Held = on; return Task.CompletedTask; }
        private SensorAdjustment _adjustment = SensorAdjustment.None;
        public override SensorAdjustment? Adjustment => _adjustment;
        public override Task<bool> AdjustAsync(SensorAdjustment adjustment) { _adjustment = adjustment.Normalized(); return Task.FromResult(true); }
        public override void Dispose() { }
    }
}
