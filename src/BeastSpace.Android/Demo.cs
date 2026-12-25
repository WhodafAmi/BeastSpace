using System.Diagnostics;
using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Droid;

/// <summary>Поддельные очки для проверки в эмуляторе: голова плавно поворачивается или стоит на месте.</summary>
public sealed class DemoGlasses(bool still) : GlassesLink
{
    public override int ProductId => 0x1201;
    public override double ImuRate => 500;
    public override bool ImuRunning => true;
    public override float Temperature => 30;
    public override bool BiasReady => true;
    public override Vector3 GyroBias => default;
    private SensorAdjustment _adjustment = SensorAdjustment.None;
    public override SensorAdjustment? Adjustment => _adjustment;
    public override Task<bool> AdjustAsync(SensorAdjustment a) { _adjustment = a; return Task.FromResult(true); }
    public override void Recalibrate() { }
    public override Task<bool> StartImuAsync(int rateCode) => Task.FromResult(true);
    public override Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800) => Task.FromResult<VitureFrame?>(new VitureFrame((ushort)(id + VitureProtocol.ReplyOffset), [0, 4]));
    public override HeadPose Pose
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            double t = now / (double)Stopwatch.Frequency;
            return still ? new(Quaternion.Identity, default, now, true)
                : new(Quaternion.CreateFromYawPitchRoll((float)(0.15 * Math.Sin(t)), 0, 0), new Vector3(0, (float)(0.15 * Math.Cos(t)), 0), now, true);
        }
    }
    public override void Dispose() { }
}
