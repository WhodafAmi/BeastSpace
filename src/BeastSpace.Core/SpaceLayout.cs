namespace BeastSpace.Core;

/// <summary>Поверхность, на которой стоят экраны.</summary>
public enum SpaceSurface
{
    /// <summary>Ровная стена вокруг пользователя: все панели вертикальны, ряды не сходятся и не пересекаются.</summary>
    Cylinder,
    /// <summary>Каждая панель наклонена к глазам.</summary>
    Sphere,
}

/// <summary>
/// Расстановка экранов без пересечений. Место задаётся в градусах: U — курс, V — высота.
/// На стене V — тангенс угла, поэтому ряды складываются точно, как прямоугольники на плоскости.
/// </summary>
public static class SpaceLayout
{
    private const double Deg = 180 / Math.PI;
    /// <summary>Просвет между соседними экранами, градусы.</summary>
    public const double Gap = 1;
    private const double Snap = 2.5;

    /// <summary>Место экрана, видимое из глаз: от центра (U, V) на HalfU в стороны, на Up вверх и на Down вниз.</summary>
    public readonly record struct Box(double U, double V, double HalfU, double Down, double Up)
    {
        public double Top => V + Up;
        public double Bottom => V - Down;
    }

    public static Box BoxOf(ScreenConfig s, SpaceSurface surface) => BoxAt(s, s.Yaw, s.Pitch, surface);

    /// <summary>
    /// Обходит край панели в пространстве. Углы плоской панели дальше от глаз, чем её середина, и видны ниже,
    /// поэтому по одним ширине и высоте соседние ряды немного заслоняли бы друг друга.
    /// </summary>
    private static Box BoxAt(ScreenConfig s, double yaw, double pitch, SpaceSurface surface)
    {
        var at = s.Clone();
        // Обе поверхности симметричны вокруг вертикали: курс на форму не влияет.
        (at.Yaw, at.Pitch) = (0, pitch);
        var world = ScreenGeometry.World(at, surface);
        double v = ToV(pitch, surface), half = 0, down = 0, up = 0;
        const int steps = 8;
        foreach (int side in new[] { -1, 1 })
        for (int row = -1; row <= 1; row++)
        {
            double turned = 0, last = 0;
            for (int i = 0; i <= steps; i++)
            {
                var p = System.Numerics.Vector3.Transform(ScreenGeometry.PointOn(s, side * i / (2f * steps), row / 2f), world);
                double u = Math.Atan2(p.X, -p.Z) * Deg, e = Math.Atan2(p.Y, Math.Sqrt(p.X * p.X + p.Z * p.Z)) * Deg;
                // Широкий изогнутый экран заходит за спину: считаем пройденный угол без скачка на 360°.
                turned = i == 0 ? u : turned + Turn(u - last);
                last = u;
                half = Math.Max(half, Math.Abs(turned));
                double h = ToV(e, surface) - v;
                (down, up) = (Math.Max(down, -h), Math.Max(up, h));
            }
        }
        return new Box(yaw, v, Math.Min(180, half), down, up);
    }

    public static double ToV(double pitch, SpaceSurface surface) => surface == SpaceSurface.Sphere ? pitch : Math.Tan(Math.Clamp(pitch, -80, 80) / Deg) * Deg;
    public static double ToPitch(double v, SpaceSurface surface) => surface == SpaceSurface.Sphere ? v : Math.Atan(v / Deg) * Deg;

    /// <summary>Самый большой угол по высоте: выше стена уходит слишком далеко.</summary>
    public static double MaxPitch(SpaceSurface surface) => surface == SpaceSurface.Sphere ? 85 : 65;

    private static double Turn(double a) => Math.IEEERemainder(a, 360);

    public static bool Overlap(in Box a, in Box b) =>
        Math.Abs(Turn(a.U - b.U)) < a.HalfU + b.HalfU - 0.05 && a.Bottom < b.Top - 0.05 && b.Bottom < a.Top - 0.05;

    public static bool Overlap(ScreenConfig a, ScreenConfig b, SpaceSurface surface) => Solid(a) && Solid(b) && Overlap(BoxOf(a, surface), BoxOf(b, surface));

    /// <summary>Закреплённые перед глазами и выключенные экраны места на стене не занимают.</summary>
    private static bool Solid(ScreenConfig s) => s is { Enabled: true, HeadLocked: false };

    /// <summary>Сдвигает экран в ближайшее свободное место, а рядом с соседями выравнивает по их краям.</summary>
    public static void Resolve(ScreenConfig s, IEnumerable<ScreenConfig> all, SpaceSurface surface)
    {
        if (!Solid(s)) return;
        var others = all.Where(o => !ReferenceEquals(o, s) && Solid(o)).Select(o => BoxOf(o, surface)).ToList();
        if (others.Count == 0) return;
        var self = BoxOf(s, surface);
        double maxV = ToV(MaxPitch(surface), surface);
        var shapes = new Dictionary<double, Box>();
        Box Shape(double v) => shapes.TryGetValue(v, out var b) ? b : shapes[v] = BoxAt(s, 0, ToPitch(v, surface), surface);
        bool Free(double u, double v) { var b = Shape(v) with { U = u }; return others.All(o => !Overlap(b, o)); }
        var vs = new List<double>();
        foreach (var o in others)
            vs.AddRange([Settle(o.Top + Gap, up: true, Shape), Settle(o.Bottom - Gap, up: false, Shape), o.V, o.Top - self.Up, o.Bottom + self.Down]);
        vs.RemoveAll(v => Math.Abs(v) > maxV);
        // Ближайший оборот: сосед за спиной не должен тянуть экран через весь круг.
        IEnumerable<double> Us(double v) => others.SelectMany(o =>
        {
            double w = Shape(v).HalfU, du = o.HalfU + w + Gap, ou = self.U + Turn(o.U - self.U);
            return new[] { ou - du, ou + du, ou, ou - o.HalfU + w, ou + o.HalfU - w };
        });
        double Near(IEnumerable<double> list, double x) => list.Append(double.MaxValue).MinBy(c => Math.Abs(c - x)) is var c && Math.Abs(c - x) <= Snap ? c : x;
        double sv = Near(vs, self.V), su = Near(Us(sv), self.U);
        if (!Free(su, sv))
        {
            if (Free(self.U, self.V)) (su, sv) = (self.U, self.V);
            else
            {
                var best = vs.Append(Math.Clamp(self.V, -maxV, maxV)).Distinct().SelectMany(v => Us(v).Append(self.U).Select(u => (U: u, V: v))).OrderBy(p => (p.U - self.U) * (p.U - self.U) + (p.V - self.V) * (p.V - self.V)).Where(p => Free(p.U, p.V)).Take(1).ToList();
                if (best.Count == 0) return;
                (su, sv) = best[0];
            }
        }
        Put(s, su, sv, surface);
    }

    /// <summary>Высота, на которой край панели касается edge. Форма зависит от высоты, поэтому подбирается за несколько шагов.</summary>
    private static double Settle(double edge, bool up, Func<double, Box> shape)
    {
        double v = edge;
        for (int i = 0; i < 12; i++) { var b = shape(v); v = up ? edge + b.Down : edge - b.Up; }
        return v;
    }

    private static void Put(ScreenConfig s, double u, double v, SpaceSurface surface)
    {
        // Прибавление нуля убирает «−0».
        s.Yaw = Math.Round(Turn(u), 2) + 0.0;
        s.Pitch = Math.Round(Math.Clamp(ToPitch(v, surface), -85, 85), 2) + 0.0;
    }

    public const double MinDistance = 0.3, MaxDistance = 20;

    /// <summary>Среднее расстояние до экранов, стоящих в пространстве.</summary>
    public static double MeanDistance(IEnumerable<ScreenConfig> all) => all.Where(Solid).Select(s => s.Distance).DefaultIfEmpty(2).Average();

    /// <summary>
    /// Отодвигает (factor больше 1) или приближает все экраны разом. Их размер в метрах прежний, поэтому дальние выглядят меньше,
    /// а места сдвигаются вместе с размерами: расстановка остаётся той же и без пересечений.
    /// </summary>
    public static void Scale(IEnumerable<ScreenConfig> all, double factor, SpaceSurface surface)
    {
        var screens = all.Where(Solid).ToList();
        if (screens.Count == 0 || !double.IsFinite(factor) || factor <= 0) return;
        factor = Math.Clamp(factor, Math.Min(1, screens.Max(s => MinDistance / s.Distance)), Math.Max(1, screens.Min(s => MaxDistance / s.Distance)));
        var before = screens.Select(s => BoxOf(s, surface)).ToList();
        foreach (var s in screens) s.Distance = Math.Round(s.Distance * factor, 3);
        // Насколько изменились видимые размеры: во столько же раз сближаются или расходятся середины.
        double across = screens.Select((s, i) => BoxOf(s, surface).HalfU / before[i].HalfU).Average();
        double upright = screens.Select((s, i) => { var b = BoxOf(s, surface); return (b.Up + b.Down) / (before[i].Up + before[i].Down); }).Average();
        double maxV = ToV(MaxPitch(surface), surface);
        for (int i = 0; i < screens.Count; i++)
            Put(screens[i], Math.Clamp(before[i].U * across, -180, 180), Math.Clamp(before[i].V * upright, -maxV, maxV), surface);
        // От центра наружу: задетый краем экран уступает тому, что ближе к взгляду.
        var placed = new List<ScreenConfig>();
        foreach (var s in screens.OrderBy(s => Math.Abs(s.Yaw) + Math.Abs(s.Pitch)))
        {
            if (placed.Any(o => Overlap(s, o, surface))) Resolve(s, placed.Append(s), surface);
            placed.Add(s);
        }
    }

    /// <summary>Ставит ряды друг над другом вплотную. Высота 0 приходится на ряд anchor, а без него — на середину.</summary>
    public static void Stack(IReadOnlyList<IReadOnlyList<ScreenConfig>> rows, int? anchor, SpaceSurface surface, double centerU = 0, double anchorV = 0)
    {
        if (rows.Count == 0) return;
        int from = anchor ?? 0;
        var center = new double[rows.Count];
        Box Row(int i, double v)
        {
            var all = rows[i].Select(s => BoxAt(s, 0, ToPitch(v, surface), surface)).ToList();
            return new Box(0, v, 0, all.Max(b => b.Down), all.Max(b => b.Up));
        }
        void Fill(double start)
        {
            center[from] = start;
            for (int i = from - 1; i >= 0; i--) { int r = i; center[i] = Settle(Row(i + 1, center[i + 1]).Top + Gap, true, v => Row(r, v)); }
            for (int i = from + 1; i < rows.Count; i++) { int r = i; center[i] = Settle(Row(i - 1, center[i - 1]).Bottom - Gap, false, v => Row(r, v)); }
        }
        Fill(anchorV);
        // Без опорного ряда середина всей стопки приходится на anchorV.
        for (int i = 0; anchor is null && i < 12; i++) Fill(center[0] + anchorV - (Row(0, center[0]).Top + Row(rows.Count - 1, center[^1]).Bottom) / 2);
        for (int i = 0; i < rows.Count; i++)
        {
            var widths = rows[i].Select(s => BoxAt(s, 0, ToPitch(center[i], surface), surface).HalfU).ToList();
            double u = centerU - widths.Sum() - Gap * (rows[i].Count - 1) / 2;
            for (int n = 0; n < rows[i].Count; n++)
            {
                Put(rows[i][n], u + widths[n], center[i], surface);
                u += 2 * widths[n] + Gap;
            }
        }
    }

    /// <summary>
    /// «Вернуть экраны на места»: каждый экран снова стоит в пространстве, ровно и чётко, рядами по три; первый — прямо перед глазами,
    /// настоящие экраны компьютера — снизу. Прежние места не учитываются: они могли сбиться.
    /// </summary>
    public static void Restore(IReadOnlyList<ScreenConfig> all, SpaceSurface surface, double fovDiagonal)
    {
        var screens = all.Where(s => s.Enabled).ToList();
        foreach (var s in screens)
        {
            (s.HeadLocked, s.Yaw, s.Pitch, s.Roll, s.TiltX, s.TiltY, s.Distance) = (false, 0, 0, 0, 0, 0, 2);
            s.SetPixelPerfect(fovDiagonal);
        }
        var host = screens.Where(s => s.Source == ScreenSource.Physical).ToList();
        var own = screens.Except(host).ToList();
        var rows = new List<IReadOnlyList<ScreenConfig>>();
        for (int i = 0; i < own.Count;)
        {
            var row = new List<ScreenConfig>();
            double width = 0;
            for (; i < own.Count && row.Count < 3; i++)
            {
                double w = BoxOf(own[i], surface).HalfU * 2;
                if (row.Count > 0 && width + w > 200) break;
                width += w;
                row.Add(own[i]);
            }
            // Первый экран ряда — в середине, как в готовой раскладке «Три в ряд».
            if (row.Count == 3) (row[0], row[1]) = (row[1], row[0]);
            rows.Insert(0, row);
        }
        Stack(rows, rows.Count - 1, surface);
        Layouts.AddHost(own, host, surface, fovDiagonal);
    }

    /// <summary>«Расставить ровно»: сохраняет порядок экранов, но собирает их в прямые ряды без щелей и пересечений.</summary>
    public static void Tidy(IEnumerable<ScreenConfig> all, SpaceSurface surface)
    {
        var rows = new List<List<ScreenConfig>>();
        foreach (var s in all.Where(Solid).OrderByDescending(s => BoxOf(s, surface).V))
        {
            (s.Roll, s.TiltX, s.TiltY) = (0, 0, 0);
            var b = BoxOf(s, surface);
            var row = rows.LastOrDefault();
            if (row is null || row.Average(x => BoxOf(x, surface).V) - b.V > Math.Min(b.Up, row.Min(x => BoxOf(x, surface).Down))) rows.Add(row = []);
            row.Add(s);
        }
        if (rows.Count == 0) return;
        for (int i = 0; i < rows.Count; i++)
        {
            rows[i] = [.. rows[i].OrderBy(s => s.Yaw)];
            // В полный круг больше не помещается: остальное уходит в ряд выше.
            double Width(List<ScreenConfig> r) => r.Sum(s => BoxOf(s, surface).HalfU * 2 + Gap);
            if (rows[i].Count < 2 || Width(rows[i]) <= 350) continue;
            int half = rows[i].Count / 2;
            var upper = rows[i][..half];
            rows[i] = rows[i][half..];
            rows.Insert(i, upper);
            i--;
        }
        int anchor = Enumerable.Range(0, rows.Count).MinBy(i => Math.Abs(rows[i].Average(s => BoxOf(s, surface).V)));
        Stack(rows, anchor, surface);
    }
}

/// <summary>Раскладка рабочего стола Windows, повторяющая расстановку в пространстве: курсор переходит туда, где стоит соседний экран.</summary>
public static class DesktopLayout
{
    /// <summary>Возвращает левые верхние углы. Первый экран списка — опорный, он остаётся в (0, 0).</summary>
    public static (int X, int Y)[] Arrange(IReadOnlyList<ScreenConfig> screens, SpaceSurface surface)
    {
        int n = screens.Count;
        var result = new (int X, int Y)[n];
        if (n == 0) return result;
        var box = screens.Select(s => SpaceLayout.BoxOf(s, surface)).ToArray();
        var placed = new List<int> { 0 };
        while (placed.Count < n)
        {
            // Следующим встаёт экран, который ближе всех к уже поставленным: так цепочка соседей не рвётся.
            var (next, near, _) = Enumerable.Range(0, n).Except(placed).SelectMany(i => placed.Select(j => (I: i, J: j, D: Distance(box[i], box[j])))).MinBy(p => p.D);
            result[next] = Beside(next, near);
            placed.Add(next);
        }
        return result;

        static double Distance(in SpaceLayout.Box a, in SpaceLayout.Box b)
        {
            double du = Math.Abs(Math.IEEERemainder(a.U - b.U, 360)), dv = Math.Abs(a.V - b.V);
            double gu = Math.Max(0, du - a.HalfU - b.HalfU), gv = Math.Max(0, Math.Max(a.Bottom - b.Top, b.Bottom - a.Top));
            // Сначала собирается весь ряд, даже с пустым местом внутри: иначе соседи пристроились бы к экранам сверху или снизу
            // и курсор упирался бы в щель между ними.
            return (gv > 0 ? 10 + gu + gv : 0.01 * gu) + 0.01 * Math.Sqrt(du * du + dv * dv);
        }

        (int, int) Beside(int i, int j)
        {
            var (a, b) = (box[i], box[j]);
            var (w, h, pw, ph) = (screens[i].Width, screens[i].Height, screens[j].Width, screens[j].Height);
            double du = Math.IEEERemainder(a.U - b.U, 360), dv = a.V - b.V;
            // Доля смещения от суммы половин: 1 — экраны стоят вплотную по этой оси.
            double fu = du / (a.HalfU + b.HalfU), fv = dv / (dv >= 0 ? a.Down + b.Up : a.Up + b.Down);
            double cx = result[j].X + pw / 2.0, cy = result[j].Y + ph / 2.0;
            double x, y;
            if (Math.Abs(fu) >= Math.Abs(fv))
            {
                x = du >= 0 ? result[j].X + pw : result[j].X - w;
                y = cy - Math.Clamp(fv, -0.75, 0.75) * (h + ph) / 2 - h / 2.0;
            }
            else
            {
                x = cx + Math.Clamp(fu, -0.75, 0.75) * (w + pw) / 2 - w / 2.0;
                y = dv >= 0 ? result[j].Y - h : result[j].Y + ph;
            }
            return Fit(i, (int)Math.Round(x), (int)Math.Round(y));
        }

        (int, int) Fit(int i, int x, int y)
        {
            var (w, h) = (screens[i].Width, screens[i].Height);
            bool Free(int px, int py) => placed.All(j => px >= result[j].X + screens[j].Width || px + w <= result[j].X || py >= result[j].Y + screens[j].Height || py + h <= result[j].Y);
            bool Touches(int px, int py) => placed.Any(j =>
                (px == result[j].X + screens[j].Width || px + w == result[j].X) && py < result[j].Y + screens[j].Height && py + h > result[j].Y
                || (py == result[j].Y + screens[j].Height || py + h == result[j].Y) && px < result[j].X + screens[j].Width && px + w > result[j].X);
            var xs = placed.SelectMany(j => new[] { result[j].X - w, result[j].X + screens[j].Width, result[j].X, result[j].X + screens[j].Width - w }).Append(x).Distinct().ToList();
            var ys = placed.SelectMany(j => new[] { result[j].Y - h, result[j].Y + screens[j].Height, result[j].Y, result[j].Y + screens[j].Height - h }).Append(y).Distinct().ToList();
            // Почти совпавшие края выравниваются: щель в несколько пикселей на стыке остановила бы курсор.
            int sx = xs.MinBy(c => (Math.Abs(c - x) > w / 12, c == x, Math.Abs(c - x))), sy = ys.MinBy(c => (Math.Abs(c - y) > h / 12, c == y, Math.Abs(c - y)));
            foreach (var p in new[] { (X: sx, Y: sy), (X: sx, Y: y), (X: x, Y: sy), (X: x, Y: y) }) if (Free(p.X, p.Y) && Touches(p.X, p.Y)) return p;
            return xs.SelectMany(px => ys.Select(py => (X: px, Y: py))).Where(p => Free(p.X, p.Y) && Touches(p.X, p.Y))
                .MinBy(p => (long)(p.X - x) * (p.X - x) + (long)(p.Y - y) * (p.Y - y));
        }
    }

    /// <summary>Место, где дисплей касается остальных только углом: курсор туда случайно не попадёт.</summary>
    public static (int X, int Y) Corner(IEnumerable<(int X, int Y, int Width, int Height)> screens)
    {
        var last = screens.OrderByDescending(s => s.X + s.Width).ThenByDescending(s => s.Y + s.Height).First();
        return (last.X + last.Width, last.Y + last.Height);
    }
}
