using System.Diagnostics;
using System.Numerics;
using System.Text;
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

/// <summary>--check-space ПАПКА: 3D-экраны, фоны и калибровочный узор. Окна за краем стола, мониторы не перестраиваются.</summary>
internal static class SpaceCheck
{
    private const int W = 1920, H = 1080;

    public static async Task<int> RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var t = new StringBuilder();
        bool ok = true;
        void Check(bool good, string text) { ok &= good; t.AppendLine($"{(good ? "верно " : "ОШИБКА")} {text}"); }
        try
        {
            await Task.Run(() => Contents(Check));
            await PatternsAsync(folder, Check);
            await BackgroundsAsync(folder, t);
        }
        catch (Exception e) { t.AppendLine(e.ToString()); ok = false; }
        File.WriteAllText(Path.Combine(folder, "space.txt"), t.ToString());
        return ok ? 0 : 1;
    }

    /// <summary>Левый глаз обязан видеть только красную половину, правый — только синюю, до самого шва.</summary>
    private static void Contents(Action<bool, string> check)
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0], out ID3D11Device? d, out ID3D11DeviceContext? c).CheckError();
        using var device = d!;
        using var context = c!;
        using var gpu = new ScreenPipeline(device);
        foreach (var content in new[] { ScreenContent.SideBySide, ScreenContent.OverUnder, ScreenContent.WideSideBySide })
        {
            const int w = 800, h = 600;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool second = content == ScreenContent.OverUnder ? y >= h / 2 : x >= w / 2;
                pixels[(y * w + x) * 4 + (second ? 0 : 2)] = 255;
                pixels[(y * w + x) * 4 + 3] = 255;
            }
            using var still = new StillImage(device, context, new FrameImage(w, h, pixels));
            foreach (bool swap in new[] { false, true })
            for (int eye = 0; eye < 2; eye++)
            {
                var screen = new ScreenConfig { Width = w, Height = h, Content = content, SwapEyes = swap, Distance = 1, DiagonalInches = 40 };
                using var target = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, W, H, 1, 1, BindFlags.RenderTarget));
                using var view = device.CreateRenderTargetView(target);
                context.ClearRenderTargetView(view, new Color4(0, 0, 0, 1));
                context.RSSetViewport(new Viewport(0, 0, W, H));
                var panel = gpu.CreatePanel(new ResolvedScreen(screen, null, 0), SpaceSurface.Cylinder);
                gpu.Begin(context, view);
                gpu.Draw(context, panel.Buffer, still, new ScreenConstants
                {
                    Transform = panel.World * ScreenGeometry.View(Quaternion.Identity, 0) * ScreenGeometry.Projection(58, 100, W, H),
                    Tone = new(1, 1, 1, 1), Look = new(0, 0, 1, 0), Size = new(w, h, 0, 0), Kernel = TextFilter.Weights(25), Part = StereoContent.Part(content, eye, swap),
                });
                panel.Buffer.Dispose();
                var image = RenderEngine.ReadBack(device, context, target);
                int red = 0, blue = 0;
                for (int i = 0; i < image.Pixels.Length; i += 4) { if (image.Pixels[i + 2] > 8) red++; if (image.Pixels[i] > 8) blue++; }
                bool first = (eye == 0) != swap;
                double aspect = screen.WidthMeters / screen.HeightMeters;
                check(first ? red > 10000 && blue == 0 : blue > 10000 && red == 0, $"{StereoContent.Name(content)}{(swap ? ", глаза поменяны" : "")}, {(eye == 0 ? "левый" : "правый")} глаз: красных {red}, синих {blue}, форма {aspect:F2}");
            }
        }
    }

    private static readonly DisplayInfo Flat = new("CHECK", "", "", -30000, 100, W, H, 120, false, false, 1), Stereo = new("CHECK", "", "", -30000, 100, W * 2, H, 60, false, false, 1);

    /// <summary>Измеряет узор в готовом кадре и проверяет всю цепочку: поворот на рассчитанный угол ставит предмет точно на линию.</summary>
    private static async Task PatternsAsync(string folder, Action<bool, string> check)
    {
        var pose = Looking(0, 0);
        var ws = new Workspace { TearGuard = false, Smoothing = 0, Zoom = 130, OffsetX = 0 };
        using (var engine = new RenderEngine(Flat, new Scene(ws, [], false), () => pose))
        {
            async Task<FrameImage> Shot(string name) { await Task.Delay(350); var f = await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)); Diagnostics.SavePng(f, Path.Combine(folder, name)); return f; }
            engine.ShowHint(UI.HintImage.Draw("Поле зрения, 1 из 3\nСовместите левую линию с предметом и нажмите пробел"), 60);
            foreach (var (kind, at) in new[] { (PatternKind.LeftLine, 384f), (PatternKind.RightLine, 1536f), (PatternKind.Center, 960f) })
            {
                engine.Pattern = new(kind);
                double x = Column(await Shot($"pattern-{kind}.png"), 0, W);
                check(Math.Abs(x - at) < 0.6, $"{kind}: линия на {x:F1}, должна на {at}");
            }
            engine.Pattern = new(PatternKind.Level);
            var level = await Shot("pattern-Level.png");
            double row = 0, weight = 0;
            for (int y = 0; y < H * 0.7; y++) { int g = level.Pixels[(y * W + 300) * 4 + 1]; row += g * (y + 0.5); weight += g; }
            check(Math.Abs(row / weight - H / 2.0) < 0.6, $"Level: линия на строке {row / weight:F1}, должна на {H / 2.0}");

            engine.ClearHint();
            foreach (var (fov, distance) in new[] { (58.0, 3.0), (54.0, 1.0) })
            {
                engine.SetScene(new Scene(new Workspace { TearGuard = false, Smoothing = 0, FovDiagonal = fov }, [], false));
                engine.Pattern = new(PatternKind.Anchor, distance);
                // Какой поворот между линиями мастер счёл бы именно этим полем зрения.
                double low = 0, high = 1.5;
                for (int i = 0; i < 60; i++) { double m = (low + high) / 2; if (CalibrationMath.FovDiagonal(m, CalibrationPattern.Line, distance) < fov) low = m; else high = m; }
                pose = Looking((float)(-low / 2), 0);
                double left = Column(await Shot($"anchor-{fov}-left.png"), 0, W);
                pose = Looking((float)(low / 2), 0);
                double right = Column(await Shot($"anchor-{fov}-right.png"), 0, W);
                check(Math.Abs(left - 384) < 1.5 && Math.Abs(right - 1536) < 1.5, $"Поле зрения {fov}°, предмет в {distance} м, поворот {low * 180 / Math.PI:F2}°: предмет на {left:F1} и {right:F1}, линии на 384 и 1536");
            }
        }
        pose = Looking(0, 0);
        using var stereo = new RenderEngine(Stereo, new Scene(new Workspace { TearGuard = false, IpdMm = 65 }, [], true), () => pose);
        stereo.Pattern = new(PatternKind.Eyes);
        await Task.Delay(400);
        Diagnostics.SavePng(await stereo.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "pattern-Eyes.png"));
        stereo.Pattern = new(PatternKind.Depth, 2);
        await Task.Delay(400);
        var depth = await stereo.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Diagnostics.SavePng(depth, Path.Combine(folder, "pattern-Depth.png"));
        double l = Column(depth, 0, W), r = Column(depth, W, W), apart = 0.065 / 2 / ScreenGeometry.TanHalfHorizontal(58) * W / 2;
        check(Math.Abs(l - r - apart) < 1, $"Depth: в левом глазу {l:F1}, в правом {r:F1}, разница должна быть {apart:F1}");
    }

    private static async Task BackgroundsAsync(string folder, StringBuilder t)
    {
        string photo = Path.Combine(folder, "panorama.jpg");
        SavePanorama(photo);
        var shown = Session.Displays().First(d => d.Primary);
        var ws = new Workspace { TearGuard = false, Smoothing = 0, BackgroundImage = photo, BackgroundBrightness = 80 };
        var screen = new ScreenConfig { Source = ScreenSource.Physical, Width = shown.Width, Height = shown.Height, DiagonalInches = 42, Distance = 2.4, Pitch = 4 };
        foreach (bool stereo in new[] { false, true })
        {
            var pose = Looking(0, 0);
            using var engine = new RenderEngine(stereo ? Stereo : Flat, new Scene(ws, [new(screen, shown.DeviceName, 0, shown)], stereo), () => pose);
            foreach (var background in Enum.GetValues<SpaceBackground>())
            {
                if (stereo && background is not SpaceBackground.Mountains) continue;
                var next = ws.Clone();
                next.Background = background;
                engine.SetScene(new Scene(next, [new(screen, shown.DeviceName, 0, shown)], stereo));
                await Task.Delay(450);
                foreach (var (name, yaw, pitch) in new[] { ("front", 0f, 0f), ("left", 35f, 3f), ("up", -40f, 28f), ("back", 180f, 0f) })
                {
                    if (stereo && name != "front") continue;
                    pose = Looking(yaw * MathF.PI / 180, pitch * MathF.PI / 180);
                    await Task.Delay(100);
                    Diagnostics.SavePng(await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, $"back-{background}{(stereo ? "-3d" : "")}-{name}.png"));
                }
                t.AppendLine($"Фон {background}{(stereo ? " 3D" : "")}: {engine.Stats?.CpuMs:F1} мс процессора");
            }
        }
    }

    internal static HeadPose Looking(float yaw, float pitch) => new(Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0), default, Stopwatch.GetTimestamp(), true);

    /// <summary>Середина самой яркой зелёной линии в верхней трети кадра.</summary>
    internal static double Column(FrameImage f, int from, int width)
    {
        var sums = new long[width];
        int top = f.Height / 5, bottom = f.Height * 2 / 5;
        // У метки глубины линия только в нижней половине.
        for (int part = 0; part < 2; part++)
            for (int y = top; y < bottom; y++)
                for (int x = 0; x < width; x++) sums[x] += f.Pixels[((y + (part == 0 ? 0 : f.Height * 2 / 5)) * f.Width + from + x) * 4 + 1] is > 60 and var g ? g : 0;
        int best = Array.IndexOf(sums, sums.Max());
        double sum = 0, weight = 0;
        for (int x = Math.Max(0, best - 12); x < Math.Min(width, best + 13); x++) { sum += sums[x] * (x + 0.5); weight += sums[x]; }
        return weight == 0 ? -1 : sum / weight;
    }

    private static void SavePanorama(string path)
    {
        const int w = 4096, h = 2048;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(System.Windows.Media.Colors.SteelBlue, System.Windows.Media.Colors.DarkOliveGreen, 90), null, new System.Windows.Rect(0, 0, w, h));
            var pen = new Pen(Brushes.White, 3);
            for (int i = 0; i < 24; i++) dc.DrawLine(pen, new(i * w / 24.0, 0), new(i * w / 24.0, h));
            for (int i = 1; i < 12; i++) dc.DrawLine(pen, new(0, i * h / 12.0), new(w, i * h / 12.0));
            for (int i = 0; i < 24; i++) dc.DrawText(new FormattedText($"{(i * 15 + 180) % 360}°", System.Globalization.CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, new Typeface("Segoe UI"), 40, Brushes.Yellow, 1), new(i * w / 24.0 + 8, h / 2.0 - 60));
        }
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
