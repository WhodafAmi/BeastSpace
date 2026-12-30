using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BeastSpace;

/// <summary>
/// --check-picture ПАПКА: качество картинки числами, без очков и без виртуальных мониторов. Страница текста с каймой ClearType
/// проходит настоящий путь: шейдер экрана, сжатие и распаковка H.264, доворот — и сравнивается с исходником.
/// </summary>
internal static class PictureCheck
{
    private const int W = 1920, H = 1080;

    public static async Task<int> RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var page = Page(clearType: true);
        var plain = Page(clearType: false);
        return await Task.Run(() =>
        {
            var t = new StringBuilder();
            int code = 0;
            try
            {
                D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? d, out ID3D11DeviceContext? c).CheckError();
                using var device = d!;
                using var context = c!;
                using (var mt = device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
                Diagnostics.SavePng(page, Path.Combine(folder, "0-monitor.png"));
                foreach (var (name, source, clean, detail) in new[] { ("1-before", page, false, 1.0), ("2-clean", page, true, 1.0), ("3-clean-dense", page, true, Reprojection.FineDetail), ("4-gray-text", plain, true, Reprojection.FineDetail) })
                {
                    var (image, ms, bytes, size) = Pass(device, context, source, clean, detail);
                    Diagnostics.SavePng(image, Path.Combine(folder, name + ".png"));
                    t.AppendLine($"{name}: кадр {size}, кайма {Fringe(image):F1}, цветной текст {Fringe(image, 1040):F1} (монитор {Fringe(source, 1040):F1}), контраст букв {Contrast(image):F1} (монитор: кайма {Fringe(source):F1}, контраст {Contrast(source):F1}), цвета ±{ColorError(image, source):F1} из 255, сжатие+распаковка {ms:F1} мс, {bytes / 1024} КБ на кадр");
                }
            }
            catch (Exception e) { t.AppendLine(e.ToString()); code = 1; }
            File.WriteAllText(Path.Combine(folder, "picture.txt"), t.ToString());
            return code;
        });
    }

    /// <summary>
    /// --check-link ПАПКА: весь мост внутри одного компьютера — поддельные очки, сеть, сжатие, доворот — с обычным и плотным кадром.
    /// Показывает настоящие экраны, ничего не перестраивая; окно за краем стола. Геометрия обоих кадров обязана совпасть.
    /// </summary>
    public static async Task<int> LinkAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var t = new StringBuilder();
        int code = 0;
        BridgeViewer.TestLeft = -30000;
        var shown = Session.Displays().First(d => d.Primary);
        var display = new DisplayInfo(shown.DeviceName, "Поддельные очки", "", 0, 0, W, H, 120, false, false, 1);
        var ws = new Workspace { Screens = [new ScreenConfig { Source = ScreenSource.Physical, SourceName = shown.DeviceName, Width = shown.Width, Height = shown.Height, Yaw = 6 }] };
        ws.Screens[0].SetPixelPerfect(ws.FovDiagonal);
        var shots = new List<FrameImage>();
        try
        {
            foreach (double detail in new[] { 1, Reprojection.FineDetail })
            {
                using var glasses = new Diagnostics.FakeGlasses(true);
                var config = new BridgeConfig { Port = 47831, Name = "Проверка" };
                config.Normalize();
                using var host = new BridgeHost(config, new Diagnostics.CheckOwner(folder, true), () => glasses, new WindowsHost(() => display, windowed: true));
                var peer = new BridgePeer { Address = "127.0.0.1", Port = host.Port, Secret = config.ShareSecret };
                using var client = await BridgeClient.ConnectAsync(peer, ["127.0.0.1"], host.Port, new BridgeHello(BridgeRequest.Connect, BridgeBeacon.NewId(), "Проверка"), 120);
                client.Detail = detail;
                for (int i = 0; client.Display is null && i < 50; i++) await Task.Delay(100);
                if (client.Glasses is { } far)
                {
                    // Кнопки очков: возврат настройки доходит без ожидания ответа, а та сторона знает, что кнопки заняты.
                    await far.PostAsync(VitureProtocol.SetBrightness, [3, 0]);
                    await far.HoldButtonsAsync(true);
                    int now = await far.GetAsync(VitureProtocol.GetBrightness);
                    bool held = glasses.Held;
                    await far.HoldButtonsAsync(false);
                    bool fine = now == 3 && held && !glasses.Held;
                    if (!fine) code = 1;
                    t.AppendLine($"×{detail}: кнопки очков через мост: яркость {now} из 3, заняты {held}, потом {glasses.Held} — {(fine ? "верно" : "ОШИБКА")}");
                }
                using (var engine = new RenderEngine(client.Display, new Scene(ws, [new(ws.Screens[0], shown.DeviceName, 0, shown)], false), () => client.Glasses?.Pose ?? default, client))
                {
                    await Task.Delay(5000);
                    var viewer = host.Viewer as BridgeViewer ?? throw new InvalidOperationException("Показ не открылся.");
                    shots.Add(await viewer.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Diagnostics.SavePng(shots[^1], Path.Combine(folder, $"link-{detail}.png"));
                    var s = engine.Stats;
                    // Узор калибровки обязан лечь на те же точки очков, что и без моста, даже если голова повёрнута.
                    engine.Pattern = new(PatternKind.LeftLine);
                    await Task.Delay(700);
                    if (detail == 1)
                    {
                        var bytes = await client.CaptureTraceAsync();
                        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
                        if (zip.GetEntry("frames.csv") is null || zip.Entries.Count(e => e.Name.EndsWith(".jpg")) != 3) code = 1;
                        await File.WriteAllBytesAsync(Path.Combine(folder, "trace.zip"), bytes);
                    }
                    double line = SpaceCheck.Column(await viewer.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(3)), 0, W);
                    bool exact = Math.Abs(line - 384) < 0.7;
                    if (!exact) code = 1;
                    t.AppendLine($"×{detail}: линия калибровки через мост на {line:F1}, должна на 384 — {(exact ? "верно" : "ОШИБКА")}");
                    t.AppendLine($"×{detail}: кадр {s?.Width}×{s?.Height}, мост {s?.LinkMs:F1} мс, худший {client.TakeWorstMs():F0} мс, показ {viewer.Stats}, опозданий по данным с той стороны {client.State?.Stalls}");
                }
            }
            // Общий кадр для телефона: компьютер шлёт экраны плоскими и расстановку к ним; с закреплением в очках — один.
            foreach (bool native in new[] { false, true })
            {
                using var glasses = new Diagnostics.FakeGlasses(true);
                var config = new BridgeConfig { Port = 47831, Name = "Проверка" };
                config.Normalize();
                using var host = new BridgeHost(config, new Diagnostics.CheckOwner(folder, true), () => glasses, new WindowsHost(() => display, windowed: true, atlas: true, native: native));
                var peer = new BridgePeer { Address = "127.0.0.1", Port = host.Port, Secret = config.ShareSecret };
                using var client = await BridgeClient.ConnectAsync(peer, ["127.0.0.1"], host.Port, new BridgeHello(BridgeRequest.Connect, BridgeBeacon.NewId(), "Проверка"), 40);
                for (int i = 0; client.Display is null && i < 50; i++) await Task.Delay(100);
                var five = Enumerable.Range(0, 5).Select(i => new ScreenConfig { Source = ScreenSource.Physical, SourceName = shown.DeviceName, Width = 1920, Height = 1080, Yaw = (i - 2) * 41 }).ToList();
                using var engine = new RenderEngine(client.Display, new Scene(new Workspace { Screens = five }, [.. five.Select(s => new ResolvedScreen(s, shown.DeviceName, 0, shown))], false), () => client.Glasses?.Pose ?? default, client);
                await Task.Delay(5000);
                var viewer = host.Viewer as BridgeViewer ?? throw new InvalidOperationException("Показ не открылся.");
                Diagnostics.SavePng(await viewer.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(3)), Path.Combine(folder, native ? "link-flat.png" : "link-atlas.png"));
                var s = engine.Stats;
                bool fine = (s?.Width, s?.Height) == (native ? (1920, 1088) : (Atlas.Width, Atlas.Height)) && viewer.LastLayout is { } got && got.Flat == native && got.Screens.Length == (native ? 1 : 5) && viewer.Stats is { Decoded: > 5 };
                if (!fine) code = 1;
                t.AppendLine($"{(native ? "закрепление в очках" : "общий кадр")}: {s?.Width}×{s?.Height}, экранов в расстановке {viewer.LastLayout?.Screens.Length}, мост {s?.LinkMs:F1} мс, показ {viewer.Stats} — {(fine ? "верно" : "ОШИБКА")}");
            }
            double Difference(int dx)
            {
                long sum = 0, n = 0;
                for (int y = 200; y < H - 200; y += 3)
                for (int x = 200; x < W - 200; x += 3, n++) sum += Math.Abs(shots[0].Pixels[(y * W + x) * 4 + 1] - shots[1].Pixels[(y * W + x + dx) * 4 + 1]);
                return sum / (double)n;
            }
            if (shots.Any(s => (s.Width, s.Height) != (W, H))) t.AppendLine($"Размер снимка {shots[0].Width}×{shots[0].Height}");
            else
            {
                var at = Enumerable.Range(-4, 9).Select(dx => (dx, d: Difference(dx))).ToList();
                t.AppendLine($"Разница кадров по сдвигу: {string.Join("; ", at.Select(a => $"{a.dx}: {a.d:F2}"))}");
                // На мониторе в это время могли идти видео или работа: тогда ни один сдвиг не лучше других, и сравнивать нечего.
                if (at.Max(a => a.d) - at.Min(a => a.d) < 0.5) t.AppendLine("Картинка на мониторе между снимками сменилась, совпадение кадров проверяет линия калибровки.");
                else if (at.MinBy(a => a.d).dx != 0) code = 1;
            }
        }
        catch (Exception e) { t.AppendLine(e.ToString()); code = 1; }
        await Task.Run(Firewall.Remove);
        File.WriteAllText(Path.Combine(folder, "link.txt"), t.ToString());
        return code;
    }

    /// <summary>
    /// --check-remote КОД ОТЧЁТ УЗОР (или АДРЕС:ПОРТ — сначала познакомиться): 20 секунд рисует в чужие очки — телефон или другой компьютер с поддельными очками.
    /// УЗОР — имя PatternKind; Blank — обычные экраны. Снимок делают с той стороны.
    /// </summary>
    public static async Task<int> RemoteAsync(string code, string report, string pattern)
    {
        var t = new StringBuilder();
        int result = 0;
        try
        {
            string me = BridgeBeacon.NewId();
            var peer = BridgeCode.Parse(code)?.ToPeer();
            if (peer is null)
            {
                // Без секрета — знакомство: цифры пишем в отчёт, ответ дают с той стороны.
                var at = System.Net.IPEndPoint.Parse(code);
                using var limit = new CancellationTokenSource(30_000);
                peer = await BridgeConnection.PairAsync([at.Address.ToString()], at.Port, new BridgeHello(BridgeRequest.Pair, me, "Проверка"), digits => t.AppendLine($"Цифры: {digits}"), limit.Token);
                t.AppendLine($"Знакомство: разрешено, имя «{peer.Name}».");
                (peer.Address, peer.Port) = (at.Address.ToString(), at.Port);
            }
            var shown = Session.Displays().First(d => d.Primary);
            var ws = new Workspace { Background = SpaceBackground.Grid, Screens = [new ScreenConfig { Source = ScreenSource.Physical, SourceName = shown.DeviceName, Width = shown.Width, Height = shown.Height, Yaw = 6 }] };
            using var client = await BridgeClient.ConnectAsync(peer, [peer.Address], peer.Port, new BridgeHello(BridgeRequest.Connect, me, "Проверка"), 40);
            for (int i = 0; client.Display is null && i < 50; i++) await Task.Delay(100);
            using var engine = new RenderEngine(client.Display ?? throw new InvalidOperationException("Та сторона не прислала дисплей."), new Scene(ws, [new(ws.Screens[0], shown.DeviceName, 0, shown)], false), () => client.Glasses?.Pose ?? default, client);
            if (Enum.Parse<PatternKind>(pattern) is var kind and not PatternKind.Blank) engine.Pattern = new(kind);
            double slowest = double.MaxValue;
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1000);
                if (i > 4) slowest = Math.Min(slowest, engine.Stats?.DrawnFps ?? 0);
                if (i % 5 == 4) t.AppendLine($"{i + 1} с: нарисовано {engine.Stats?.DrawnFps:F0}/с, мост {engine.Stats?.LinkMs:F0} мс, поворот {engine.Stats?.YawDeg:F1}°; та сторона {client.State?.Width}×{client.State?.Height}, {client.State?.Fps:F0} кадр/с, опозданий {client.State?.Stalls}, ошибка «{client.State?.Error}», звук «{client.State?.Audio}»; худший кадр {client.TakeWorstMs():F0} мс");
            }
            if (slowest < 5) { result = 1; t.AppendLine("ОШИБКА: кадры на ту сторону почти не доходят."); }
        }
        catch (Exception e) { t.AppendLine(e.ToString()); result = 1; }
        File.WriteAllText(report, t.ToString());
        return result;
    }

    private static (FrameImage, double Ms, int Bytes, string Size) Pass(ID3D11Device device, ID3D11DeviceContext context, FrameImage source, bool clean, double detail)
    {
        var (w, h) = Reprojection.FrameSize(W, H, false, detail);
        float tanX = ScreenGeometry.TanHalfHorizontal(58), tanY = tanX * H / W, mx = (float)(w / (W * detail)), my = (float)(h / (H * detail));
        using var frame = Target(device, w, h);
        using var frameView = device.CreateRenderTargetView(frame);
        // Чёткий размер и поворот на долю пикселя: худший случай — буквы ложатся между точками.
        var screen = new ScreenConfig { Width = W, Height = H };
        screen.SetPixelPerfect(58);
        var head = Quaternion.CreateFromYawPitchRoll(0.00021f, 0.00017f, 0);
        using (var gpu = new ScreenPipeline(device))
        using (var still = new StillImage(device, context, source))
        {
            var panel = gpu.CreatePanel(new ResolvedScreen(screen, null, 0), SpaceSurface.Cylinder);
            context.ClearRenderTargetView(frameView, new Color4(0, 0, 0, 1));
            context.RSSetViewport(new Viewport(0, 0, w, h));
            gpu.Begin(context, frameView);
            gpu.Draw(context, panel.Buffer, still, new ScreenConstants
            {
                Transform = panel.World * ScreenGeometry.View(head, 0) * ScreenGeometry.ProjectionFromTangents(tanX * mx, tanY * my, 0, 0),
                Tone = new(1, 1, 1, 1), Look = new(0, 0, 1, 0), Size = new(W, H, 0, 0), Kernel = TextFilter.Weights(25) with { W = clean ? 1 : 0 }, Part = new(1, 1, 0, 0),
            });
            panel.Buffer.Dispose();
        }

        using var decoded = Target(device, w, h);
        var sent = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        var packets = new System.Collections.Concurrent.BlockingCollection<(int Tag, byte[] Data)>();
        double total = 0;
        int count = 0, bytes = 0;
        using (var wake = new AutoResetEvent(false))
        using (var decoder = new VideoDecoder(device, w, h, 120))
        using (var back = new Bridge.ColorConverter(device, context, w, h, 120, toVideo: false))
        using (var backView = back.OutputView(decoded))
        using (var encoder = new VideoEncoder(device, context, w, h, 120, 120, (tag, data) => packets.Add((tag, data.ToArray()))))
        {
            encoder.CanSubmit += () => wake.Set();
            using var pace = new Platform.PreciseTimer(120);
            // Полторы секунды неподвижной картинки: дольше и в очках никто не ждёт, пока текст «доведётся».
            for (int tag = 1; tag <= 180; tag++)
            {
                pace.Wait();
                for (var clock = Stopwatch.StartNew(); !encoder.Ready; wake.WaitOne(5)) if (clock.ElapsedMilliseconds > 3000) throw new InvalidOperationException("Кодировщик не отвечает.");
                sent[tag] = Stopwatch.GetTimestamp();
                encoder.Submit(frame, tag);
                while (packets.TryTake(out var p, tag == 180 ? 200 : 0))
                {
                    if (p.Tag > 60) bytes = Math.Max(bytes, p.Data.Length);
                    decoder.Decode(p.Tag, p.Data, (shown, texture, slice) =>
                    {
                        back.Convert(texture, slice, backView);
                        context.Flush();
                        if (!sent.TryRemove(shown, out long at) || shown < 60) return;
                        total += Stopwatch.GetElapsedTime(at).TotalMilliseconds;
                        count++;
                    });
                }
            }
        }

        // Доворот, как на компьютере с очками: голова успела сдвинуться на полтора пикселя.
        using var output = Target(device, W, H);
        using var outputView = device.CreateRenderTargetView(output);
        using var decodedView = device.CreateShaderResourceView(decoded);
        using var vs = device.CreateVertexShader(ShaderSource.Compile("reproject", "VsMain", "vs_5_0"));
        using var ps = device.CreatePixelShader(ShaderSource.Compile("reproject", "PsMain", "ps_5_0"));
        using var sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        using var constants = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        var turn = Quaternion.CreateFromYawPitchRoll(0.00072f, 0.00069f, 0);
        context.UpdateSubresource(new Constants { Delta = Matrix4x4.CreateFromQuaternion(turn), View = new(tanX, tanY, 0, 0), Frame = new(mx, my, 0, 1), Size = new(w, h, 0, 0) }, constants);
        context.OMSetRenderTargets(outputView);
        context.OMSetBlendState(null);
        context.RSSetState(null);
        context.RSSetViewport(new Viewport(0, 0, W, H));
        context.IASetInputLayout(null);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(vs);
        context.PSSetShader(ps);
        context.PSSetSampler(0, sampler);
        context.PSSetConstantBuffer(0, constants);
        context.PSSetShaderResource(0, decodedView);
        context.Draw(3, 0);
        return (RenderEngine.ReadBack(device, context, output), count == 0 ? 0 : total / count, bytes, $"{w}×{h}");
    }

    private static ID3D11Texture2D Target(ID3D11Device device, int w, int h) =>
        device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));

    /// <summary>Страница текста. ClearType получается так же, как у Windows: втрое более плотный рисунок раскладывается по красному, зелёному и синему.</summary>
    private static FrameImage Page(bool clearType)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, W, H));
            for (int i = 0; i < 46; i++)
            {
                var text = new FormattedText($"{i:00}  Съешь же ещё этих мягких французских булок, да выпей чаю. if (value != null) return items[{i}].Name; // il1I|0O 0123456789",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(i % 2 == 0 ? "Segoe UI" : "Consolas"), 12 + i % 4, Brushes.Black, 1);
                dc.DrawText(text, new Point(40, 20 + i * 20));
                // Справа — цветной текст, как в редакторе кода: его цвет фильтр каймы портить не должен.
                dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(1000, 20 + i * 20, W - 1000, 20));
                dc.DrawText(new FormattedText($"public static string Name{i} => \"value\";  https://example.com", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Consolas"), 13, i % 3 == 0 ? Brushes.Blue : i % 3 == 1 ? Brushes.Firebrick : Brushes.DarkOrange, 1), new Point(1040, 20 + i * 20));
            }
        }
        int k = clearType ? 3 : 1;
        var bitmap = new RenderTargetBitmap(W * k, H, 96 * k, 96, PixelFormats.Pbgra32);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        bitmap.Render(visual);
        var wide = new byte[W * k * H * 4];
        bitmap.CopyPixels(wide, W * k * 4, 0);
        if (clearType)
        {
            var page = new byte[W * H * 4];
            int[] fir = [1, 2, 3, 2, 1];
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            for (int ch = 0; ch < 3; ch++)
            {
                // Субпиксели идут слева направо: красный, зелёный, синий; в памяти порядок обратный.
                int at = x * 3 + (2 - ch), sum = 0;
                for (int n = -2; n <= 2; n++) sum += fir[n + 2] * wide[(y * W * 3 + Math.Clamp(at + n, 0, W * 3 - 1)) * 4 + ch];
                page[(y * W + x) * 4 + ch] = (byte)(sum / 9);
            }
            wide = page;
        }
        // Плашки справа внизу: по ним проверяется цвет.
        for (int i = 0; i < Patches.Length; i++)
        for (int y = 960; y < 1060; y++)
        for (int x = 40 + i * 200; x < 220 + i * 200; x++)
            for (int ch = 0; ch < 3; ch++) wide[(y * W + x) * 4 + ch] = Patches[i][ch];
        for (int i = 3; i < wide.Length; i += 4) wide[i] = 255;
        return new FrameImage(W, H, wide);
    }

    private static readonly byte[][] Patches = [[0, 0, 255], [0, 255, 0], [255, 0, 0], [0, 200, 255], [128, 128, 128], [200, 60, 180], [30, 30, 30], [235, 206, 135], [255, 255, 255]];

    /// <summary>Средняя разница между красным и синим в строках текста.</summary>
    private static double Fringe(FrameImage f, int left = 60) => Average(f, i => Math.Abs(f.Pixels[i] - f.Pixels[i + 2]), left);

    /// <summary>Средний перепад зелёного между соседними точками: чем он больше, тем чётче буквы.</summary>
    private static double Contrast(FrameImage f) => Average(f, i => Math.Abs(f.Pixels[i + 1] - f.Pixels[i + 5]));

    private static double Average(FrameImage f, Func<int, int> value, int left = 60)
    {
        long sum = 0, n = 0;
        for (int y = 40; y < 900; y++)
        for (int x = left; x < left + 400; x++, n++) sum += value((y * f.Width + x) * 4);
        return sum / (double)n;
    }

    private static double ColorError(FrameImage f, FrameImage source)
    {
        double worst = 0;
        for (int i = 0; i < Patches.Length; i++)
            for (int ch = 0; ch < 3; ch++) worst = Math.Max(worst, Math.Abs(f.Pixels[(1010 * W + 130 + i * 200) * 4 + ch] - Patches[i][ch]));
        return worst;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants { public Matrix4x4 Delta; public System.Numerics.Vector4 View, Frame, Size; }
}
