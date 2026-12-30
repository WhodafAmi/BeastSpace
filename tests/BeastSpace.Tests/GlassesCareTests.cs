using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;
using Xunit;

namespace BeastSpace.Tests;

public class GlassesCareTests
{
    [Fact]
    public async Task FreeGlassesAreLeftAlone()
    {
        var g = new Fake { Dof = 2 };
        var keeper = new DofKeeper();
        await keeper.TickAsync(g, false, true);
        await keeper.TickAsync(g, false, true);
        Assert.Empty(g.Set);
    }

    [Fact]
    public async Task OwnModeReturnsAfterTheProgramLetsGo()
    {
        var g = new Fake { Dof = 2 };
        var keeper = new DofKeeper();
        await keeper.TickAsync(g, false, true);
        await keeper.TickAsync(g, true, true);
        await keeper.TickAsync(g, true, true);
        await keeper.TickAsync(g, false, true);
        Assert.Equal([0, 2], g.Set);
    }

    [Fact]
    public void SlowEmptyAnswersAreOnlySilence()
    {
        var silence = new UsbSilence();
        for (int i = 0; i < 1000; i++) Assert.False(silence.Failed(TimeSpan.FromMilliseconds(199)));
    }

    [Fact]
    public void InstantErrorsInARowMeanGone()
    {
        var silence = new UsbSilence();
        for (int i = 1; i < UsbSilence.Limit; i++) Assert.False(silence.Failed(TimeSpan.Zero));
        silence.Heard();
        for (int i = 1; i < UsbSilence.Limit; i++) Assert.False(silence.Failed(TimeSpan.Zero));
        Assert.True(silence.Failed(TimeSpan.Zero));
    }

    private sealed class Fake : GlassesLink
    {
        public int Dof;
        public List<int> Set = [];
        public override int ProductId => 0x1201;
        public override double ImuRate => 0;
        public override bool ImuRunning => false;
        public override float Temperature => 0;
        public override bool BiasReady => false;
        public override Vector3 GyroBias => default;
        public override HeadPose Pose => default;
        public override SensorAdjustment? Adjustment => null;

        public override Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800)
        {
            if (id == VitureProtocol.SetDof) Set.Add(Dof = payload[0]);
            return Task.FromResult<VitureFrame?>(id == VitureProtocol.GetDof ? new VitureFrame(0, [0, (byte)Dof]) : new VitureFrame(0, [0]));
        }

        public override Task<bool> StartImuAsync(int rateCode) => Task.FromResult(true);
        public override void Recalibrate() { }
        public override Task<bool> AdjustAsync(SensorAdjustment adjustment) => Task.FromResult(true);
        public override void Dispose() { }
    }
}
