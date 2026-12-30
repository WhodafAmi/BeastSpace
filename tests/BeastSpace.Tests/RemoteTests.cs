using System.Net;
using System.Numerics;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class RemoteTests
{
    [Fact]
    public void InputSurvivesTheWire()
    {
        var sent = new RemoteInput(InputKind.Text, -5, 7, "Привет, świat 👋");
        Assert.Equal(sent, RemoteInput.Parse(sent.Pack()));
    }

    [Fact]
    public void BrokenInputIsIgnored()
    {
        Assert.Null(RemoteInput.Parse([1, 2]));
        Assert.Null(RemoteInput.Parse(new byte[9]));
        Assert.Null(RemoteInput.Parse(new byte[20000]));
    }

    [Fact]
    public void PhoneAnglesFollowItsTopEdge()
    {
        var (yaw, pitch) = Pointing.Angles(Quaternion.Identity);
        Assert.Equal(0, yaw, 3);
        Assert.Equal(0, pitch, 3);
        // Поворот вправо — вокруг вертикали по часовой стрелке, затем подъём верха.
        (yaw, pitch) = Pointing.Angles(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 6) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 12));
        Assert.Equal(30, yaw, 2);
        Assert.Equal(15, pitch, 2);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(35, 0)]
    [InlineData(-20, 8)]
    public void RayHitsTheScreenItIsAimedAt(double yaw, double pitch)
    {
        var screen = new ScreenConfig { Yaw = yaw, Pitch = pitch };
        screen.SetPixelPerfect(58);
        var at = ScreenGeometry.HitTest(screen, Pointing.Ray(yaw, pitch));
        Assert.NotNull(at);
        Assert.Equal(0.5, at.Value.X, 2);
        Assert.Equal(0.5, at.Value.Y, 2);
        Assert.True(ScreenGeometry.HitTest(screen, Pointing.Ray(yaw + 5, pitch))!.Value.X > 0.5);
    }

    [Fact]
    public void ExternalKeyboardKeysBecomeWindowsKeys()
    {
        Assert.Equal('A', KeyMap.Windows(29));
        Assert.Equal('0', KeyMap.Windows(7));
        Assert.Equal(0x0D, KeyMap.Windows(66));
        Assert.Equal(0x1B, KeyMap.Windows(111));
        Assert.Equal(0x7B, KeyMap.Windows(142));
        // «Назад» и громкость остаются телефону.
        Assert.Equal(0, KeyMap.Windows(4));
        Assert.Equal(0, KeyMap.Windows(24));
    }

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("100.101.102.103", true)]
    [InlineData("100.200.0.1", false)]
    [InlineData("8.8.8.8", false)]
    public void OnlyHomeAndVpnAddressesAreShared(string ip, bool expected) => Assert.Equal(expected, OwnAddresses.Reachable(IPAddress.Parse(ip)));
}
