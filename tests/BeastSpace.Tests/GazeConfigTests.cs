using BeastSpace.Core;
using System.Text.Json;
using Xunit;

public class GazeConfigTests
{
    [Fact]
    public void GlassesClicksRequireExplicitOptIn()
    {
        Assert.False(new GazeConfig().Buttons);
        Assert.False(JsonSerializer.Deserialize<GazeConfig>("""{"Buttons":true}""")!.Buttons);
        var saved = JsonSerializer.Serialize(new GazeConfig { Buttons = true });
        Assert.True(JsonSerializer.Deserialize<GazeConfig>(saved)!.Buttons);
    }
}
