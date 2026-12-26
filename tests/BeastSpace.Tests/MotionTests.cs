using System.Numerics;
using BeastSpace.Core;
using Xunit;

public class MotionTests
{
    [Fact]
    public void SubpixelLagIsLimitedEvenWhenDotRoundsToOne()
    {
        var smoother = new PoseSmoother();
        smoother.Update(Quaternion.Identity, .2f, 0, .002f);
        var input = Quaternion.CreateFromYawPitchRoll(.0004f, 0, 0);
        var output = smoother.Update(input, .2f, 0, .002f);
        var lag = 2 * Math.Abs((Quaternion.Conjugate(output) * input).Y);
        Assert.InRange(lag, .000173, .000176);
    }
    [Theory]
    [InlineData(1.5, 60)]
    [InlineData(3, 66)]
    public void PreviewUsesMeasuredDistanceAndTrialIpd(double distance, double ipd)
    {
        var bars = new CalibrationPattern(PatternKind.Depth, distance, ipd).Bars(0.5f, 1.6f, 72);
        Assert.Equal(ipd / (1000 * distance), bars[0].X, 6);
        Assert.Equal(-bars[0].X, bars[1].X);
        Assert.Equal(0, bars[0].Eye);
        Assert.Equal(1, bars[1].Eye);
    }
}