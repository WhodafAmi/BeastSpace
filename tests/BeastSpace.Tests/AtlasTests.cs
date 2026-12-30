using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class AtlasTests
{
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(9)]
    public void TilesStayInsideAndDoNotOverlap(int count)
    {
        var tiles = Atlas.Place([.. Enumerable.Repeat((1920, 1080), count)]);
        Assert.Equal(count, tiles.Length);
        foreach (var t in tiles) Assert.True(t.X >= 0 && t.Y >= 0 && t.X + t.Width <= Atlas.Width && t.Y + t.Height <= Atlas.Height, $"{t}");
        for (int i = 0; i < count; i++)
            for (int k = i + 1; k < count; k++)
                Assert.False(tiles[i].X < tiles[k].X + tiles[k].Width && tiles[k].X < tiles[i].X + tiles[i].Width && tiles[i].Y < tiles[k].Y + tiles[k].Height && tiles[k].Y < tiles[i].Y + tiles[i].Height);
    }

    [Fact]
    public void FourScreensKeepEveryPixelAndFiveKeepMostOfThem()
    {
        Assert.All(Atlas.Place([.. Enumerable.Repeat((1920, 1080), 4)]), t => Assert.Equal((1920, 1080), (t.Width, t.Height)));
        Assert.All(Atlas.Place([.. Enumerable.Repeat((1920, 1080), 5)]), t => Assert.True(t.Width >= 1360));
    }

    [Fact]
    public void LayoutSurvivesTheWire()
    {
        var layout = new AtlasLayout(7, SpaceSurface.Cylinder, 66, true, false, SpaceBackground.None, 50, [new(new ScreenConfig { Yaw = 41, Distance = 2.5 }, 0.3f, 0.4f, 0.5f, 0.6f)]);
        var back = System.Text.Json.JsonSerializer.Deserialize<AtlasLayout>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(layout))!;
        Assert.Equal((7, SpaceSurface.Cylinder, 41.0, 2.5, 0.5f), (back.FromTag, back.Surface, back.Screens[0].Screen.Yaw, back.Screens[0].Screen.Distance, back.Screens[0].X));
    }
}
