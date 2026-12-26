using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;
using Xunit;

namespace BeastSpace.Tests;

public class PoseKeeperTests
{
    private const float Deg = MathF.PI / 180;
    private static HeadPose At(float yaw, float pitch = 0) => new(Quaternion.CreateFromYawPitchRoll(yaw * Deg, pitch * Deg, 0), default, 1, true);
    private static (float Yaw, float Pitch) See(ViewController view, in HeadPose p)
    {
        var (y, a) = ViewController.YawPitch(view.Update(p.Orientation, 0, 0.01f));
        return (y / Deg, a / Deg);
    }

    [Fact]
    public void Screens_stay_where_they_were_after_the_glasses_reconnect()
    {
        var view = new ViewController { Smoothing = 0 };
        var keeper = new PoseKeeper();
        keeper.Take(At(120), view, true);
        Assert.Equal(30, See(view, keeper.Take(At(150), view, true)).Yaw, 0.3);
        // Пока датчика нет, картинка стоит, а не прыгает в ноль.
        var gone = keeper.Take(default, view, true);
        Assert.False(gone.Valid);
        Assert.Equal(30, See(view, gone).Yaw, 0.3);
        // Новый отсчёт с нуля: смотрим туда же, видим то же. Высота берётся настоящая.
        var (yaw, pitch) = See(view, keeper.Take(At(0, -15), view, true));
        Assert.Equal(30, yaw, 0.3);
        Assert.Equal(-15, pitch, 0.3);
        Assert.Equal(50, See(view, keeper.Take(At(20, -15), view, true)).Yaw, 0.3);
    }

    [Fact]
    public void Center_is_taken_from_the_first_real_pose()
    {
        var view = new ViewController { Smoothing = 0 };
        var keeper = new PoseKeeper();
        // Вывод начался раньше датчика и центрировался по пустой позе.
        view.Recenter(keeper.Take(default, view, true).Orientation, true);
        var (yaw, pitch) = See(view, keeper.Take(At(70, -25), view, true));
        Assert.Equal(0, yaw, 0.3);
        Assert.Equal(0, pitch, 0.3);
    }

    [Fact]
    public void New_center_only_when_the_glasses_are_really_put_on()
    {
        var w = new WearWatch();
        Assert.False(w.Update(false, 0));
        Assert.True(w.Update(true, 4));
        Assert.False(w.Update(true, 5));
        Assert.False(w.Update(false, 10));
        Assert.False(w.Update(true, 15));
        Assert.False(w.Update(false, 20));
        Assert.True(w.Update(true, 60));
        // Вывод начался уже на голове: центр выбрал сам человек.
        Assert.False(new WearWatch().Update(true, 0));
    }

    [Fact]
    public void Forgotten_screen_goes_back_with_its_tilt_and_size()
    {
        var s = new ScreenConfig { Yaw = 40, Pitch = 5, Distance = 2, DiagonalInches = 70, TiltY = 3 };
        var g = new ScreenGrab(s, 40, 5);
        g.Update(0, 0, SpaceSurface.Sphere);
        g.Next(0, 0);
        g.Update(30, 20, SpaceSurface.Sphere);
        g.Next(30, 20);
        g.Update(30, 40, SpaceSurface.Sphere);
        s.DiagonalInches = 90;
        g.Cancel();
        Assert.Equal((40d, 5d, 2d, 70d, 0d, 3d), (s.Yaw, s.Pitch, s.Distance, s.DiagonalInches, s.TiltX, s.TiltY));
    }

    [Theory]
    [InlineData(1, 0, SpaceSurface.Sphere)]
    [InlineData(3, 2, SpaceSurface.Sphere)]
    [InlineData(5, 1, SpaceSurface.Cylinder)]
    [InlineData(8, 1, SpaceSurface.Cylinder)]
    [InlineData(0, 2, SpaceSurface.Sphere)]
    public void Restored_screens_stand_straight_around_the_first_one(int own, int host, SpaceSurface surface)
    {
        var rnd = new Random(7);
        ScreenConfig Messy(ScreenSource source) => new()
        {
            Source = source, Yaw = rnd.Next(-180, 180), Pitch = rnd.Next(-60, 60), TiltX = rnd.Next(-80, 80), TiltY = 30, Roll = 15, HeadLocked = rnd.Next(2) == 0, Distance = 1 + rnd.Next(12), DiagonalInches = 20 + rnd.Next(200),
        };
        var all = Enumerable.Range(0, own).Select(_ => Messy(ScreenSource.Virtual)).Concat(Enumerable.Range(0, host).Select(_ => Messy(ScreenSource.Physical))).ToList();
        SpaceLayout.Restore(all, surface, 58);
        Assert.Equal(own + host, all.Count);
        Assert.All(all, s => Assert.Equal((false, 0d, 0d, 0d), (s.HeadLocked, s.Roll, s.TiltX, s.TiltY)));
        if (own > 2) Assert.Equal((0d, 0d), (Math.Round(all[0].Yaw, 1), Math.Round(all[0].Pitch, 1)));
        for (int i = 0; i < all.Count; i++)
            for (int j = 0; j < i; j++) Assert.False(SpaceLayout.Overlap(all[i], all[j], surface), $"{i} и {j}");
        Assert.All(all.Where(s => s.Source == ScreenSource.Physical), s => Assert.True(own == 0 || s.Pitch < all[0].Pitch));
    }
}
