namespace BeastSpace.Core;

/// <summary>Готовые раскладки. Углы подобраны под поле зрения Beast (около 50° по горизонтали).</summary>
public static class Layouts
{
    public static readonly IReadOnlyList<(string Id, string Name)> All =
    [
        ("one", "Один большой"),
        ("two", "Два рядом"),
        ("three", "Три дугой"),
        ("stack", "Два друг над другом"),
        ("grid4", "Сетка 2×2"),
        ("five", "Пять: 3 + 2 сверху"),
        ("wall6", "Стена 3×2"),
        ("eight", "Кольцо 360° из 8"),
        ("ultra", "Ультраширокий 5120×1440"),
        ("code", "Код: центр + 2 вертикальных"),
        ("cockpit", "Кокпит: 4K + 4 боковых"),
    ];

    public static List<ScreenConfig> Build(string id, int hz)
    {
        if (hz <= 0) hz = 60;
        List<ScreenConfig> list = id switch
        {
            "one" => [Make(0, 0, 2560, 1440, 46)],
            "two" => [Make(-21, 0), Make(21, 0)],
            "three" => [Make(0, 0), Make(-42, 0), Make(42, 0)],
            "stack" => [Make(0, -11), Make(0, 13)],
            "grid4" => [Make(-19, -10, angle: 36), Make(19, -10, angle: 36), Make(-19, 12, angle: 36), Make(19, 12, angle: 36)],
            "five" => [Make(0, 0), Make(-42, 0), Make(42, 0), Make(-21, 24), Make(21, 24)],
            "wall6" => [Make(0, -10), Make(-42, -10), Make(42, -10), Make(0, 14), Make(-42, 14), Make(42, 14)],
            "eight" => Enumerable.Range(0, 8).Select(i => Make(i <= 4 ? i * 45 : i * 45 - 360, 0)).ToList(),
            "ultra" => [Make(0, 0, 5120, 1440, 88, curvature: 100)],
            "code" => [Make(0, 0, 2560, 1440, 46), Make(-37, 0, 1080, 1920, 22), Make(37, 0, 1080, 1920, 22)],
            "cockpit" => [Make(0, 0, 3840, 2160, 48, scale: 150), Make(-46, 11, angle: 38), Make(46, 11, angle: 38), Make(-46, -12, angle: 38), Make(46, -12, angle: 38)],
            _ => throw new ArgumentException($"Неизвестная раскладка: {id}", nameof(id)),
        };
        for (int i = 0; i < list.Count; i++)
        {
            list[i].Name = $"Монитор {i + 1}";
            list[i].Hz = hz;
        }
        return list;
    }

    private static ScreenConfig Make(double yaw, double pitch, int w = 1920, int h = 1080, double angle = 40, double curvature = 0, int scale = 100)
    {
        var s = new ScreenConfig { Yaw = yaw, Pitch = pitch, Width = w, Height = h, Curvature = curvature, ScalePercent = scale };
        // У изогнутого экрана угол считается по дуге, у плоского — по хорде.
        if (curvature >= 100) s.DiagonalInches = Math.Round(s.Distance * angle * Math.PI / 180 * Math.Sqrt(s.Aspect * s.Aspect + 1) / s.Aspect / 0.0254, 1);
        else s.SetAngularWidth(angle);
        return s;
    }

    /// <summary>
    /// Раскладывает прямоугольники рабочего стола Windows в том же порядке, что экраны стоят в пространстве:
    /// ряды по высоте, внутри ряда слева направо. Координаты начинаются от (x0, y0) вправо и вниз.
    /// </summary>
    public static IReadOnlyList<(int X, int Y)> ArrangeDesktop(IReadOnlyList<ScreenConfig> screens, int x0, int y0)
    {
        var result = new (int, int)[screens.Count];
        var rows = new List<List<int>>();
        foreach (int i in Enumerable.Range(0, screens.Count).OrderByDescending(i => screens[i].Pitch))
        {
            var row = rows.LastOrDefault();
            if (row is null || Math.Abs(screens[row[0]].Pitch - screens[i].Pitch) > 9) rows.Add(row = []);
            row.Add(i);
        }
        int y = y0;
        foreach (var row in rows)
        {
            int x = x0;
            foreach (int i in row.OrderBy(i => screens[i].Yaw))
            {
                result[i] = (x, y);
                x += screens[i].Width;
            }
            y += row.Max(i => screens[i].Height);
        }
        return result;
    }
}
