namespace BeastSpace.Core;

/// <summary>Готовые раскладки. Экраны сразу чёткого размера и стоят ровными рядами.</summary>
public static class Layouts
{
    public static readonly IReadOnlyList<(string Id, string Name)> All =
    [
        ("one", "Один большой"),
        ("two", "Два рядом"),
        ("three", "Три в ряд"),
        ("stack", "Два друг над другом"),
        ("grid4", "Сетка 2×2"),
        ("five", "Пять: 3 + 2 сверху"),
        ("wall6", "Стена 3×2"),
        ("eight", "Кольцо 360° из 8"),
        ("ultra", "Ультраширокий 5120×1440"),
        ("code", "Код: центр + 2 вертикальных"),
        ("cockpit", "Кокпит: 4K + 4 боковых"),
    ];

    /// <param name="host">Настоящие экраны компьютера: встают рядом под остальными.</param>
    public static List<ScreenConfig> Build(string id, int hz, SpaceSurface surface = SpaceSurface.Cylinder, IReadOnlyList<ScreenConfig>? host = null, double fovDiagonal = 58)
    {
        if (hz <= 0) hz = 60;
        var list = new List<ScreenConfig>();
        ScreenConfig New(int w = 1920, int h = 1080, int scale = 100, double curvature = 0)
        {
            var s = new ScreenConfig { Name = $"Монитор {list.Count + 1}", Width = w, Height = h, Hz = hz, ScalePercent = scale, Curvature = curvature };
            s.SetPixelPerfect(fovDiagonal);
            list.Add(s);
            return s;
        }
        // Первым создаётся главный экран: он получает номер 1 и место прямо перед глазами.
        List<List<ScreenConfig>> rows;
        int? anchor = 0;
        switch (id)
        {
            case "one": rows = [[New(2560, 1440, 125)]]; break;
            case "two": rows = [[New(), New()]]; break;
            case "three": rows = [Three()]; break;
            case "stack": { var a = New(); rows = [[New()], [a]]; anchor = 1; break; }
            case "grid4": { List<ScreenConfig> below = [New(), New()]; rows = [[New(), New()], below]; anchor = null; break; }
            case "five": { var below = Three(); rows = [[New(), New()], below]; anchor = 1; break; }
            case "wall6": { var below = Three(); rows = [Three(), below]; anchor = 1; break; }
            case "eight":
            {
                var ring = Enumerable.Range(0, 8).Select(_ => New()).ToList();
                // Восемь чётких экранов заняли бы 410°, поэтому кольцо чуть мельче.
                for (int i = 0; i < 8; i++) { ring[i].SetAngularWidth(43.5); ring[i].Yaw = i <= 4 ? i * 45 : i * 45 - 360; }
                rows = [];
                break;
            }
            case "ultra": rows = [[New(5120, 1440, 125, 100)]]; break;
            case "code": { var a = New(2560, 1440, 125); rows = [[New(1080, 1920), a, New(1080, 1920)]]; break; }
            case "cockpit":
            {
                var main = New(3840, 2160, 150);
                var m = SpaceLayout.BoxOf(main, surface);
                foreach (int side in new[] { -1, 1 })
                foreach (int up in new[] { 1, -1 })
                {
                    var s = New();
                    var b = SpaceLayout.BoxOf(s, surface);
                    s.Pitch = Math.Round(SpaceLayout.ToPitch(up * (b.Up + SpaceLayout.Gap / 2), surface), 2);
                    s.Yaw = Math.Round(side * (m.HalfU + SpaceLayout.BoxOf(s, surface).HalfU + SpaceLayout.Gap), 2);
                }
                rows = [];
                break;
            }
            default: throw new ArgumentException($"Неизвестная раскладка: {id}", nameof(id));
        }
        SpaceLayout.Stack(rows, anchor, surface);
        AddHost(list, host ?? [], surface, fovDiagonal);
        return list;

        List<ScreenConfig> Three() { var center = New(); return [New(), center, New()]; }
    }

    /// <summary>Ставит настоящие экраны компьютера рядом под виртуальными, как ноутбук на столе.</summary>
    public static void AddHost(List<ScreenConfig> screens, IReadOnlyList<ScreenConfig> host, SpaceSurface surface, double fovDiagonal)
    {
        if (host.Count == 0) return;
        foreach (var s in host) s.SetPixelPerfect(fovDiagonal);
        // Ниже смотрят только на то, что прямо под центром: боковые вертикальные экраны ряду не мешают.
        double half = host.Sum(s => SpaceLayout.BoxOf(s, surface).HalfU) + SpaceLayout.Gap;
        var above = screens.Where(s => s is { Enabled: true, HeadLocked: false }).Select(s => SpaceLayout.BoxOf(s, surface)).Where(b => Math.Abs(b.U) < half + b.HalfU).ToList();
        double bottom = above.Count == 0 ? double.NaN : above.Min(b => b.Bottom) - SpaceLayout.Gap;
        // На сфере нижний ряд сходится клином, поэтому точное место подбирает Resolve.
        SpaceLayout.Stack([host], 0, surface, 0, double.IsNaN(bottom) ? 0 : bottom - host.Max(s => SpaceLayout.BoxOf(s, surface).Up));
        screens.AddRange(host);
        foreach (var s in host) SpaceLayout.Resolve(s, screens, surface);
    }
}
