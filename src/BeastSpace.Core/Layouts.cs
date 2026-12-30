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
        ("focus", "Работа: большой по центру + 2 боковых"),
        ("columns", "Документы и ленты: 3 вертикальных"),
        ("chat", "Игра + чат справа"),
        ("stream", "Стрим: чат, игра, пульт"),
        ("cinema", "Кино и игры: изогнутый 21:9"),
        ("light", "Лёгкий: 2 небольших для слабой видеокарты"),
        ("monitoring", "Мониторинг: 4 × 2"),
    ];

    /// <param name="host">Настоящие экраны компьютера: встают рядом под остальными.</param>
    /// <summary>Место для нового экрана: продолжает средний ряд вправо, потом влево, а когда по бокам далеко — встаёт сверху.</summary>
    public static void Place(ScreenConfig s, IReadOnlyList<ScreenConfig> screens, SpaceSurface surface)
    {
        var row = screens.Where(x => x is { Enabled: true, HeadLocked: false } && Math.Abs(x.Pitch) < 8).Select(x => SpaceLayout.BoxOf(x, surface)).ToList();
        if (row.Count > 0)
        {
            double half = SpaceLayout.BoxOf(s, surface).HalfU, right = row.Max(b => b.U + b.HalfU), left = row.Min(b => b.U - b.HalfU);
            (s.Yaw, s.Pitch) = right + half <= 90 ? (right + half + SpaceLayout.Gap, 0) : left - half >= -90 ? (left - half - SpaceLayout.Gap, 0) : (0, 30);
        }
        SpaceLayout.Resolve(s, screens, surface);
    }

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
            case "focus": { var a = New(2560, 1440, 125); rows = [[New(), a, New()]]; break; }
            case "columns": { var a = New(1080, 1920); rows = [[New(1080, 1920), a, New(1080, 1920)]]; break; }
            case "chat": { var a = New(); rows = [[a, New(1080, 1920)]]; break; }
            case "stream": { var a = New(); rows = [[New(1080, 1920), a, New()]]; break; }
            case "cinema": rows = [[New(2560, 1080, 100, 80)]]; break;
            case "light": rows = [[New(1600, 900), New(1600, 900)]]; break;
            case "monitoring": { List<ScreenConfig> below = [New(), New(), New(), New()]; rows = [[New(), New(), New(), New()], below]; anchor = null; break; }
            default: throw new ArgumentException($"Неизвестная раскладка: {id}", nameof(id));
        }
        SpaceLayout.Stack(rows, anchor, surface);
        // Где главный экран не в середине ряда, ряд сдвигается так, чтобы игра или работа были прямо перед глазами.
        if (id is "chat" or "stream")
        {
            double shift = list[0].Yaw;
            foreach (var s in list) s.Yaw = Math.Round(s.Yaw - shift, 2);
        }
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
        double v = double.IsNaN(bottom) ? 0 : bottom - host.Max(s => SpaceLayout.BoxOf(s, surface).Up);
        SpaceLayout.Stack([host], 0, surface, 0, v);
        // Опущенный экран на стене занимает по высоте другой угол: без поправки он вставал бы впритык к верхним,
        // и Windows могла бы принять их за один ряд.
        if (!double.IsNaN(bottom)) SpaceLayout.Stack([host], 0, surface, 0, v + bottom - host.Max(s => SpaceLayout.BoxOf(s, surface).Top));
        screens.AddRange(host);
        foreach (var s in host) SpaceLayout.Resolve(s, screens, surface);
    }
}
