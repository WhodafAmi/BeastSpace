using System.Numerics;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class LayoutTests
{
    /// <summary>Проверяет по настоящей трёхмерной геометрии: ни один луч из глаз не должен попадать в два экрана сразу.</summary>
    internal static void AssertApart(IReadOnlyList<ScreenConfig> list, SpaceSurface surface, string what)
    {
        for (int i = 0; i < list.Count; i++)
        for (int u = 0; u <= 12; u++)
        for (int v = 0; v <= 12; v++)
        {
            var s = list[i];
            var mesh = ScreenGeometry.BuildMesh(s);
            int column = (int)Math.Round((0.01 + u / 12.0 * 0.98) * ScreenGeometry.Columns);
            var top = mesh[column * 2].Position;
            var point = Vector3.Normalize(Vector3.Transform(top with { Y = top.Y * (1 - v / 6f) * 0.99f }, ScreenGeometry.World(s, surface)));
            var look = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(-point.X, -point.Z), MathF.Asin(point.Y), 0);
            for (int j = 0; j < list.Count; j++)
                if (j != i) Assert.True(ScreenGeometry.HitTest(list[j], look, surface) is null, $"{what}: «{s.Name}» и «{list[j].Name}» пересекаются");
        }
    }

    private static ScreenConfig Laptop() => new() { Name = "Ноутбук", Source = ScreenSource.Physical, Width = 2560, Height = 1600, ScalePercent = 150 };

    [Theory]
    [InlineData(SpaceSurface.Cylinder)]
    [InlineData(SpaceSurface.Sphere)]
    public void Layouts_with_the_laptop_screen_never_overlap(SpaceSurface surface)
    {
        foreach (var (id, _) in Layouts.All)
        {
            var list = Layouts.Build(id, 60, surface, [Laptop()]);
            Assert.Single(list, s => s.Source == ScreenSource.Physical);
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++) Assert.False(SpaceLayout.Overlap(list[i], list[j], surface), $"{id}: {list[i].Name} и {list[j].Name}");
            AssertApart(list, surface, id);
        }
    }

    [Fact]
    public void Crisp_size_maps_one_screen_pixel_to_one_glasses_pixel()
    {
        var s = new ScreenConfig { Width = 1920, Height = 1080 };
        s.SetPixelPerfect(58);
        Assert.Equal(1, s.TexelsPerPixel(58), 0.002);
        s.Distance = 5;
        s.SetPixelPerfect(58);
        Assert.Equal(1, s.TexelsPerPixel(58), 0.002);
        var scaled = new ScreenConfig { Width = 3840, Height = 2160, ScalePercent = 150 };
        scaled.SetPixelPerfect(58);
        Assert.Equal(1.5, scaled.TexelsPerPixel(58), 0.002);
    }

    [Fact]
    public void Stacked_rows_stay_straight_and_flush()
    {
        var list = Layouts.Build("wall6", 60);
        foreach (var column in list.GroupBy(s => Math.Round(s.Yaw)))
        {
            Assert.Equal(2, column.Count());
            var b = column.Select(s => SpaceLayout.BoxOf(s, SpaceSurface.Cylinder)).OrderBy(x => x.V).ToArray();
            Assert.Equal(SpaceLayout.Gap, b[1].Bottom - b[0].Top, 0.1);
        }
    }

    [Theory]
    [InlineData(SpaceSurface.Cylinder)]
    [InlineData(SpaceSurface.Sphere)]
    public void Dropping_a_screen_onto_others_moves_it_to_the_nearest_free_place(SpaceSurface surface)
    {
        var random = new Random(7);
        for (int round = 0; round < 60; round++)
        {
            var list = Layouts.Build(new[] { "three", "five", "wall6", "code" }[round % 4], 60, surface, [Laptop()]);
            var s = list[random.Next(list.Count)];
            (s.Yaw, s.Pitch) = (random.NextDouble() * 200 - 100, random.NextDouble() * 80 - 40);
            var wished = SpaceLayout.BoxOf(s, surface);
            SpaceLayout.Resolve(s, list, surface);
            Assert.All(list.Where(o => o != s), o => Assert.False(SpaceLayout.Overlap(s, o, surface)));
            var got = SpaceLayout.BoxOf(s, surface);
            Assert.True(Math.Abs(got.V - wished.V) < 130 && Math.Abs(Math.IEEERemainder(got.U - wished.U, 360)) < 130, $"{round}: {wished} → {got}");
        }
    }

    [Fact]
    public void A_free_place_is_kept_and_close_edges_snap()
    {
        var a = new ScreenConfig();
        a.SetPixelPerfect(58);
        var b = a.Clone(true);
        (b.Yaw, b.Pitch) = (90, 20);
        SpaceLayout.Resolve(b, [a, b], SpaceSurface.Cylinder);
        Assert.Equal((90d, 20d), (b.Yaw, b.Pitch));
        (b.Yaw, b.Pitch) = (53, 1.5);
        SpaceLayout.Resolve(b, [a, b], SpaceSurface.Cylinder);
        Assert.Equal(0, b.Pitch);
        Assert.Equal(SpaceLayout.BoxOf(a, 0).HalfU * 2 + SpaceLayout.Gap, b.Yaw, 0.1);
        // Экран перед глазами висит поверх всех и никого не отодвигает.
        a.HeadLocked = true;
        (b.Yaw, b.Pitch) = (3, 4);
        SpaceLayout.Resolve(b, [a, b], SpaceSurface.Cylinder);
        Assert.Equal((3d, 4d), (b.Yaw, b.Pitch));
    }

    [Fact]
    public void Tidy_straightens_a_crooked_pile_of_ten()
    {
        var random = new Random(3);
        var list = Enumerable.Range(0, 10).Select(i =>
        {
            var s = new ScreenConfig { Name = $"{i}", Yaw = random.Next(-90, 90), Pitch = random.Next(-30, 30), Roll = 4, TiltX = 9, Curvature = i % 2 * 100 };
            s.SetPixelPerfect(58);
            return s;
        }).ToList();
        SpaceLayout.Tidy(list, SpaceSurface.Cylinder);
        AssertApart(list, SpaceSurface.Cylinder, "десять");
        Assert.All(list, s => Assert.Equal((0d, 0d), (s.Roll, s.TiltX)));
        Assert.Contains(list, s => Math.Abs(s.Pitch) < 0.01);
        var before = list.Select(s => (s.Yaw, s.Pitch)).ToList();
        SpaceLayout.Tidy(list, SpaceSurface.Cylinder);
        Assert.Equal(before, list.Select(s => (s.Yaw, s.Pitch)));
    }

    [Fact]
    public void Desktop_repeats_the_neighbours_from_space()
    {
        var list = Layouts.Build("five", 60, host: [new ScreenConfig { Source = ScreenSource.Physical, Width = 1920, Height = 1080 }]);
        // Опорный — экран ноутбука: он основной и стоит в начале координат.
        var order = new[] { 5, 0, 1, 2, 3, 4 };
        var p = DesktopLayout.Arrange(order.Select(i => list[i]).ToList(), SpaceSurface.Cylinder);
        var at = order.Select((screen, i) => (screen, i)).ToDictionary(x => x.screen, x => p[x.i]);
        // «Пять»: 2-й экран создан главным рядом первым, центр ряда стоит прямо над ноутбуком.
        int center = Enumerable.Range(0, 5).Single(i => Math.Abs(list[i].Yaw) < 1 && Math.Abs(list[i].Pitch) < 1);
        int left = Enumerable.Range(0, 5).Single(i => list[i].Yaw < -30 && Math.Abs(list[i].Pitch) < 1), right = Enumerable.Range(0, 5).Single(i => list[i].Yaw > 30 && Math.Abs(list[i].Pitch) < 1);
        Assert.Equal((0, 0), at[5]);
        Assert.Equal((0, -1080), at[center]);
        Assert.Equal((-1920, -1080), at[left]);
        Assert.Equal((1920, -1080), at[right]);
        var above = Enumerable.Range(0, 5).Where(i => list[i].Pitch > 10).OrderBy(i => list[i].Yaw).ToArray();
        Assert.Equal(-2160, at[above[0]].Y);
        Assert.InRange(at[above[0]].X, -1000, -920);
        Assert.Equal((at[above[0]].X + 1920, -2160), at[above[1]]);
    }

    [Fact]
    public void Removed_middle_screen_leaves_no_wall_for_the_cursor()
    {
        ScreenConfig At(double yaw, double pitch) => new() { Width = 1920, Height = 1080, Yaw = yaw, Pitch = pitch };
        var p = DesktopLayout.Arrange([At(-20, -25), At(20, -25), At(-45, 0), At(45, 0)], SpaceSurface.Cylinder);
        Assert.Equal((1920, 0), p[1]);
        Assert.Equal(-1080, p[2].Y);
        Assert.Equal((p[2].X + 1920, -1080), p[3]);
    }

    [Fact]
    public void Two_real_monitors_stay_side_by_side_on_the_desktop()
    {
        ScreenConfig Pc() => new() { Source = ScreenSource.Physical, Width = 1920, Height = 1080 };
        foreach (var (id, _) in Layouts.All)
        {
            var list = Layouts.Build(id, 60, host: [Pc(), Pc()]);
            var order = list.Where(s => s.Source == ScreenSource.Physical).Concat(list.Where(s => s.Source == ScreenSource.Virtual)).ToList();
            Assert.True((1920, 0) == DesktopLayout.Arrange(order, SpaceSurface.Cylinder)[1], id);
        }
    }

    [Fact]
    public void Desktop_never_overlaps_and_every_screen_touches_another()
    {
        foreach (var (id, _) in Layouts.All)
        {
            var list = Layouts.Build(id, 60, host: [Laptop()]);
            list.Reverse();
            var p = DesktopLayout.Arrange(list, SpaceSurface.Cylinder);
            var r = list.Select((s, i) => (p[i].X, p[i].Y, s.Width, s.Height)).ToArray();
            Assert.Equal((0, 0), p[0]);
            for (int i = 0; i < r.Length; i++)
            {
                bool touches = false;
                for (int j = 0; j < r.Length; j++)
                {
                    if (i == j) continue;
                    int ox = Math.Min(r[i].X + r[i].Width, r[j].X + r[j].Width) - Math.Max(r[i].X, r[j].X), oy = Math.Min(r[i].Y + r[i].Height, r[j].Y + r[j].Height) - Math.Max(r[i].Y, r[j].Y);
                    Assert.False(ox > 0 && oy > 0, $"{id}: {i} и {j}");
                    touches |= ox == 0 && oy > 0 || oy == 0 && ox > 0;
                }
                Assert.True(touches, $"{id}: экран {i} оторван");
            }
            var (x, y) = DesktopLayout.Corner(r);
            Assert.All(r, d => Assert.True(x >= d.X + d.Width));
            Assert.Contains(r, d => x == d.X + d.Width && y == d.Y + d.Height);
        }
    }

    [Fact]
    public void Old_profile_is_upgraded_once()
    {
        var c = new AppConfig { Workspaces = [new Workspace { Screens = [new ScreenConfig { Yaw = -10 }, new ScreenConfig { Yaw = 5, Pitch = 12 }] }] };
        Assert.True(c.Upgrade(() => [Laptop()]));
        var list = c.Workspaces[0].Screens;
        Assert.Equal(3, list.Count);
        AssertApart(list, SpaceSurface.Cylinder, "профиль");
        Assert.False(c.Upgrade(() => throw new InvalidOperationException()));
    }

    [Fact]
    public void Driver_keeps_running_when_its_file_already_has_the_modes()
    {
        List<ScreenConfig> one = [new()], known = [new(), new() { Width = 2560, Height = 1440, Hz = 120 }], other = [new() { Width = 2222, Height = 1111 }];
        string xml = VddSettings.Build(one, "AMD & Radeon");
        Assert.True(VddSettings.Covers(xml, known, "AMD & Radeon"));
        Assert.False(VddSettings.Covers(xml, other, "AMD & Radeon"));
        Assert.False(VddSettings.Covers(xml, one, ""));
        Assert.False(VddSettings.Covers("мусор", one, ""));
    }
}

public class GazeInputTests
{
    [Fact]
    public void Buttons_are_recognised_and_the_level_returns()
    {
        var d = new ButtonDecoder();
        Assert.Null(d.SetRest(VitureProtocol.ReportBrightness, 5));
        var up = d.Decode(VitureProtocol.ReportBrightness, 6)!.Value;
        Assert.Equal((GlassesButton.LeftPlus, VitureProtocol.SetBrightness), (up.Button, up.RestoreId));
        Assert.Equal(new byte[] { 5, 0 }, up.RestorePayload);
        // Эхо возврата — не нажатие.
        Assert.Null(d.Decode(VitureProtocol.ReportBrightness, 5));
        Assert.Equal(GlassesButton.LeftMinus, d.Decode(VitureProtocol.ReportBrightness, 4)!.Value.Button);
        // Второе нажатие раньше возврата.
        Assert.Equal(GlassesButton.LeftMinus, d.Decode(VitureProtocol.ReportBrightness, 3)!.Value.Button);
        d.SetRest(VitureProtocol.ReportFilm, 3);
        Assert.Equal(GlassesButton.RightPlus, d.Decode(VitureProtocol.ReportFilm, 4)!.Value.Button);
        Assert.Equal(new byte[] { 3 }, d.Decode(VitureProtocol.ReportFilm, 2)!.Value.RestorePayload);
    }

    [Theory]
    [InlineData(VitureProtocol.ReportBrightness, 8, 7)]
    [InlineData(VitureProtocol.ReportBrightness, 0, 1)]
    [InlineData(VitureProtocol.ReportVolume, 15, 14)]
    [InlineData(VitureProtocol.ReportFilm, 0, 1)]
    public void Levels_step_back_from_the_edge(ushort report, int value, int rest)
    {
        var step = new ButtonDecoder().SetRest(report, value);
        Assert.Equal(rest, step!.Value.Payload[0]);
    }

    [Fact]
    public void Mode_button_and_recenter()
    {
        var d = new ButtonDecoder();
        d.SetRest(VitureProtocol.ReportDof, 0);
        Assert.Equal(GlassesButton.Mode, d.Decode(VitureProtocol.ReportDof, 1)!.Value.Button);
        Assert.Null(d.Decode(VitureProtocol.ReportDof, 0));
        Assert.Equal(GlassesButton.Mode, d.Decode(VitureProtocol.ReportDof, 2)!.Value.Button);
        Assert.Equal(GlassesButton.Recenter, d.Decode(VitureProtocol.ReportRecenter, 0)!.Value.Button);
        Assert.Null(d.Decode(VitureProtocol.ReportWear, 1));
    }

    [Fact]
    public void Cursor_is_calm_at_rest_and_keeps_up_with_a_turn()
    {
        var c = new GazeCursor();
        var random = new Random(1);
        double worst = 0;
        for (int i = 0; i < 240; i++)
        {
            var (x, _) = c.Update(500 + random.NextDouble() * 6 - 3, 500, i / 120.0, 0.5);
            if (i > 60) worst = Math.Max(worst, Math.Abs(x - 500));
        }
        Assert.True(worst < 1.6, $"дрожит на {worst:F1}");
        double at = 0;
        for (int i = 0; i < 60; i++) at = c.Update(500 + i * 10, 500, 2 + i / 120.0, 0.5).X;
        Assert.InRange(at, 990, 1090);
    }

    [Fact]
    public void Press_returns_the_cursor_to_where_it_was_before_the_jolt()
    {
        var c = new GazeCursor();
        for (int i = 0; i <= 60; i++) c.Update(800, 400, i / 120.0, 0.3);
        for (int i = 61; i <= 72; i++) c.Update(800 + (i - 60) * 4, 400 + (i - 60) * 6, i / 120.0, 0.3);
        var (x, y) = c.Press(72 / 120.0);
        Assert.Equal((800d, 400d), (Math.Round(x), Math.Round(y)));
        Assert.Equal((x, y), c.Update(870, 480, 80 / 120.0, 0.3));
        Assert.NotEqual((x, y), c.Update(870, 480, 120 / 120.0, 0.3));
    }

    [Fact]
    public void Grabbed_screen_moves_tilts_and_goes_away_with_the_head()
    {
        var s = new ScreenConfig { Yaw = 170, Pitch = 5, Distance = 2 };
        var g = new ScreenGrab(s, 168, 4);
        g.Update(178, 10, SpaceSurface.Cylinder);
        Assert.Equal((-180d, 11d), (Math.Abs(s.Yaw) * -1, s.Pitch));
        g.Next(178, 10);
        Assert.Equal(GrabAction.Tilt, g.Action);
        g.Update(183, 7, SpaceSurface.Cylinder);
        Assert.Equal((10d, -6d, 11d), (s.TiltY, s.TiltX, s.Pitch));
        g.Next(183, 7);
        g.Update(183, 17, SpaceSurface.Cylinder);
        Assert.InRange(s.Distance, 3, 3.5);
        Assert.Equal(10, s.TiltY);
    }

    [Theory]
    [InlineData(1920, 1080, 100, 2, 3840, 2160, 200)]
    [InlineData(1920, 1080, 100, 1.5, 2880, 1620, 150)]
    [InlineData(2560, 1440, 125, 2, 5120, 2880, 250)]
    [InlineData(5120, 1440, 100, 2, 7680, 2160, 150)]
    [InlineData(1080, 1920, 100, 2, 2160, 3840, 200)]
    [InlineData(1920, 1080, 100, 1, 1920, 1080, 100)]
    public void Dense_monitor_has_more_pixels_and_the_same_size(int w, int h, int scale, double density, int dw, int dh, int dscale)
    {
        var s = new ScreenConfig { Width = w, Height = h, ScalePercent = scale };
        s.SetPixelPerfect(58);
        var d = s.Dense(density);
        Assert.Equal((dw, dh, dscale, s.Id), (d.Width, d.Height, d.ScalePercent, d.Id));
        Assert.Equal(s.WidthMeters, d.WidthMeters, 0.01);
        Assert.Equal(w, s.Width);
    }

    [Fact]
    public void Only_virtual_monitors_become_dense()
    {
        var w = new Workspace { Screens = [new ScreenConfig(), new ScreenConfig { Source = ScreenSource.Physical }] };
        w.Screens[0].SetPixelPerfect(w.FovDiagonal);
        Assert.Equal([3840, 1920], w.Dense(2).Screens.Select(s => s.Width));
        Assert.Equal([1920, 1920], w.Screens.Select(s => s.Width));
    }

    [Fact]
    public void Dense_desktop_has_no_overlaps_in_any_layout()
    {
        foreach (var (id, _) in Layouts.All)
        {
            var list = new Workspace { Screens = Layouts.Build(id, 60, host: [new ScreenConfig { Source = ScreenSource.Physical, Width = 2560, Height = 1600, ScalePercent = 150 }]) }.Dense(2).Screens;
            var p = DesktopLayout.Arrange(list, SpaceSurface.Cylinder);
            for (int i = 0; i < p.Length; i++)
            for (int j = 0; j < i; j++)
                Assert.False(Math.Min(p[i].X + list[i].Width, p[j].X + list[j].Width) > Math.Max(p[i].X, p[j].X) && Math.Min(p[i].Y + list[i].Height, p[j].Y + list[j].Height) > Math.Max(p[i].Y, p[j].Y), $"{id}: {i} и {j}");
        }
    }

    [Fact]
    public void Text_filter_keeps_brightness_and_sharpens_with_the_slider()
    {
        float previous = 0;
        foreach (double sharpness in new[] { 0.0, 25, 60, 150 })
        {
            var k = TextFilter.Weights(sharpness);
            Assert.Equal(1, 2 * (k.X + k.Y + k.Z), 5);
            Assert.True(k.X > previous);
            previous = k.X;
        }
    }
}

public class LoadAndScaleTests
{
    [Theory]
    [InlineData(SpaceSurface.Cylinder)]
    [InlineData(SpaceSurface.Sphere)]
    public void All_screens_move_away_and_back_without_overlaps(SpaceSurface surface)
    {
        var screens = Layouts.Build("three", 60, surface);
        double width = SpaceLayout.BoxOf(screens[0], surface).HalfU, distance = SpaceLayout.MeanDistance(screens);
        var order = screens.OrderBy(s => s.Yaw).Select(s => s.Id).ToList();
        foreach (double factor in new[] { 1.6, 1 / 1.6, 0.7, 1 / 0.7 })
        {
            SpaceLayout.Scale(screens, factor, surface);
            foreach (var a in screens) foreach (var b in screens) if (a != b) Assert.False(SpaceLayout.Overlap(a, b, surface), $"{factor}: {a.Name} и {b.Name}");
            Assert.Equal(order, screens.OrderBy(s => s.Yaw).Select(s => s.Id));
        }
        Assert.Equal(distance, SpaceLayout.MeanDistance(screens), 2);
        Assert.Equal(width, SpaceLayout.BoxOf(screens[0], surface).HalfU, 1);
        SpaceLayout.Scale(screens, 2, surface);
        Assert.True(SpaceLayout.BoxOf(screens[0], surface).HalfU < width);
    }

    [Fact]
    public void Dragging_the_distance_slider_keeps_screens_in_place()
    {
        var screens = Layouts.Build("three", 60);
        var start = screens.Select(s => s.Yaw).ToList();
        for (int i = 1; i <= 60; i++) SpaceLayout.Scale(screens, (2 + i * 0.05) / SpaceLayout.MeanDistance(screens), SpaceSurface.Cylinder);
        for (int i = 59; i >= 0; i--) SpaceLayout.Scale(screens, (2 + i * 0.05) / SpaceLayout.MeanDistance(screens), SpaceSurface.Cylinder);
        for (int i = 0; i < screens.Count; i++) Assert.InRange(screens[i].Yaw, start[i] - 2, start[i] + 2);
    }

    [Fact]
    public void Load_preset_is_recognised_until_changed_by_hand()
    {
        var w = new Workspace();
        Assert.Equal(LoadPreset.Quality, w.Preset);
        w.Apply(LoadPreset.Game);
        Assert.Equal((1d, 10, true), (w.Density, w.UnfocusedFps, w.HalfRate));
        Assert.Equal(LoadPreset.Game, w.Clone().Preset);
        w.UnfocusedFps = 15;
        Assert.Null(w.Preset);
    }

    [Theory]
    [InlineData(2.0, 2, 2)]
    [InlineData(3.0, 2, 1.5)]
    [InlineData(4.0, 2, 1)]
    [InlineData(2.0, 1.5, 1.5)]
    [InlineData(1.0, 2, 2)]
    public void Density_follows_distance_and_never_exceeds_the_limit(double distance, double cap, double expected)
    {
        var w = new Workspace();
        var s = new ScreenConfig { Distance = 2 };
        s.SetPixelPerfect(w.FovDiagonal);
        s.Distance = distance;
        w.Screens.Add(s);
        Assert.Equal(expected, w.FitDensity(s, cap));
        Assert.Equal((int)(1920 * expected), w.Dense(w.Densities(cap)).Screens[0].Width);
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("columns")]
    [InlineData("chat")]
    [InlineData("stream")]
    [InlineData("cinema")]
    public void Main_screen_of_a_preset_is_straight_ahead(string id)
    {
        foreach (var surface in new[] { SpaceSurface.Cylinder, SpaceSurface.Sphere })
        {
            var main = Layouts.Build(id, 60, surface)[0];
            Assert.Equal((0d, 0d), (main.Yaw, main.Pitch));
        }
    }

    [Fact]
    public void Every_preset_fits_into_the_driver()
    {
        foreach (var (id, _) in Layouts.All) Assert.InRange(Layouts.Build(id, 60).Count, 1, VddSettings.MaxMonitors);
    }

    [Fact]
    public void Still_head_is_not_predicted_and_turning_head_is()
    {
        Assert.Equal(0f, HeadFusion.Lead(0.004f, 0.05f));
        Assert.Equal(0.05f, HeadFusion.Lead(1f, 0.05f));
        Assert.InRange(HeadFusion.Lead(0.02f, 0.05f), 0.001f, 0.049f);
        // На медленном повороте прогноз уже полный, иначе экраны тянутся за головой.
        Assert.Equal(0.05f, HeadFusion.Lead(0.04f, 0.05f));
    }
}
