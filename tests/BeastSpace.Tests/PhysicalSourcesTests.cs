using BeastSpace.Core;
using Xunit;

public class PhysicalSourcesTests
{
    [Theory]
    [InlineData("A", "B")]
    [InlineData("B", "B")]
    [InlineData("offline", "offline")]
    public void ResolvePrimaryAlias(string name, string expected)
    {
        ScreenConfig main = new() { Source = ScreenSource.Physical };
        ScreenConfig other = new() { Source = ScreenSource.Physical, SourceName = name };
        PhysicalSources.Resolve([other, main], ["A", "B", "C"]);
        Assert.Equal(name, other.SourceName);
        PhysicalSources.Resolve([other, main], ["A", "B"]);
        Assert.Equal(expected, other.SourceName);
        Assert.Empty(main.SourceName);
    }
}
