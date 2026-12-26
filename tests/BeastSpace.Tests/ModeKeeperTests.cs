using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class ModeKeeperTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Stubborn_display_is_not_rearranged_every_second()
    {
        var k = new ModeKeeper();
        // Час проверок раз в секунду, а Windows каждый раз возвращает прежний режим.
        int changes = Enumerable.Range(0, 3600).Count(s => k.Try("DISPLAY3", "1920×1080@120", Now.AddSeconds(s)) > 0);
        Assert.Equal(12, changes);
    }

    [Fact]
    public void Other_mode_or_a_new_start_gets_its_own_attempts()
    {
        var k = new ModeKeeper();
        Assert.Equal((1, 2, 0), (k.Try("D", "2D", Now), k.Try("D", "2D", Now), k.Try("D", "2D", Now)));
        Assert.Equal(1, k.Try("D", "3D", Now));
        k.Forget();
        Assert.Equal(1, k.Try("D", "2D", Now));
    }
}
