using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;
using Xunit;

namespace BeastSpace.Tests;

public class CalibrationTests
{
    private const float Dt = 1f / 500;
    private static float Rad(float deg) => deg * MathF.PI / 180;

    /// <summary>Датчик с ошибкой масштаба и косой посадкой: показания считаются из настоящего движения картинки.</summary>
    private static void Feed(HeadFusion f, ref Quaternion head, ref long ns, Vector3 rate, float seconds, float gyroGain, Quaternion mount)
    {
        for (int i = 0; i < seconds / Dt; i++)
        {
            head = Quaternion.Normalize(head * HeadFusion.FromRotationVector(rate * Dt));
            ns += (long)(Dt * 1e9);
            // Датчик = картинка, повёрнутая обратно на угол посадки.
            var gyro = Vector3.Transform(rate, mount) * new Vector3(1, gyroGain, 1);
            f.Update(new ImuSample(ns, gyro, Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(head * Quaternion.Conjugate(mount))), 30), Dt);
        }
    }

    [Theory]
    [InlineData(0.98f, 1)]
    [InlineData(1.015f, 1)]
    [InlineData(1.03f, -1)]
    public void Full_turn_finds_the_gyro_scale(float gain, int direction)
    {
        var f = new HeadFusion();
        var head = Quaternion.Identity;
        long ns = 0;
        Feed(f, ref head, ref ns, Vector3.Zero, 6, gain, Quaternion.Identity);
        double Turn()
        {
            var meter = new TurnMeter();
            meter.Add(f.HeadOrientation);
            for (int i = 0; i < 120; i++) { Feed(f, ref head, ref ns, new(0, direction * MathF.PI / 6, 0), 0.1f, gain, Quaternion.Identity); meter.Add(f.HeadOrientation); }
            return meter.Angle;
        }
        var first = CalibrationMath.YawScale(Turn(), 1);
        Assert.True(first.Good, first.Text);
        Assert.Equal(1 / gain, first.Value, 0.002);
        f.Adjustment = f.Adjustment with { YawScale = (float)first.Value };
        Assert.Equal(360, Math.Abs(Turn()) * 180 / Math.PI, 0.5);
    }

    [Fact]
    public void Turn_that_missed_the_mark_is_rejected()
    {
        Assert.False(CalibrationMath.YawScale(2 * Math.PI * 0.85, 1).Good);
        Assert.False(CalibrationMath.YawScale(0.3, 1).Good);
        Assert.True(CalibrationMath.YawScale(-4 * Math.PI * 1.01, 1).Good);
        Assert.False(CalibrationMath.YawScale(0, 1).Good);
    }

    [Theory]
    [InlineData(58, 1.0)]
    [InlineData(58, 3.0)]
    [InlineData(52, 2.0)]
    [InlineData(63, 5.0)]
    public void Two_lines_give_the_true_field_of_view(double fov, double distance)
    {
        // Настоящая сцена: ось шеи в начале координат, глаза впереди, предмет строго впереди глаз. Ищем поворот, при котором он на линии.
        const double line = 0.6;
        double tan = ScreenGeometry.TanHalfHorizontal(fov) * line, neck = -ScreenGeometry.NeckToEyes.Z;
        double Side(double a)
        {
            double ex = neck * Math.Sin(a), ez = neck * Math.Cos(a), dx = -ex, dz = distance + neck - ez;
            double x = dx * Math.Cos(a) - dz * Math.Sin(a), z = dx * Math.Sin(a) + dz * Math.Cos(a);
            return -x / z;
        }
        double low = 0, high = 1;
        for (int i = 0; i < 60; i++) { double m = (low + high) / 2; if (Side(m) < tan) low = m; else high = m; }
        Assert.Equal(fov, CalibrationMath.FovDiagonal(2 * low, line, distance), 0.05);
    }

    [Fact]
    public void Field_of_view_needs_three_agreeing_measurements()
    {
        Assert.False(CalibrationMath.FovResult([]).Good);
        Assert.False(CalibrationMath.FovResult([58, 58.2]).Good);
        var ok = CalibrationMath.FovResult([57.8, 58.4, 58.1]);
        Assert.True(ok.Good);
        Assert.Equal(58.1, ok.Value, 0.001);
        Assert.False(CalibrationMath.FovResult([55, 58, 61]).Good);
        Assert.False(CalibrationMath.FovResult([20, 20, 20]).Good);
    }

    [Theory]
    [InlineData(4f, 0f)]
    [InlineData(-3f, 12f)]
    public void Level_line_finds_the_sensor_tilt(float mount, float pitch)
    {
        // Датчик повёрнут относительно картинки на −mount: картинка ровная, а датчик видит наклон.
        var seat = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Rad(mount));
        var f = new HeadFusion();
        var head = Quaternion.CreateFromYawPitchRoll(0.4f, Rad(pitch), 0);
        long ns = 0;
        Feed(f, ref head, ref ns, Vector3.Zero, 3, 1, seat);
        var m = CalibrationMath.RollResult([CalibrationMath.RollOf(f.HeadOrientation)], 0);
        Assert.True(m.Good);
        Assert.Equal(mount, m.Value, 0.05);
        f.Adjustment = new SensorAdjustment(1, (float)m.Value);
        Assert.Equal(0, CalibrationMath.RollOf(f.HeadOrientation), 0.05f);
        // Поворот вбок теперь не заваливает горизонт.
        Feed(f, ref head, ref ns, Vector3.Transform(new Vector3(0, 1, 0), Quaternion.Conjugate(head)), 0.8f, 1, seat);
        Assert.Equal(CalibrationMath.RollOf(head), CalibrationMath.RollOf(f.HeadOrientation), 0.2f);
        var error = Quaternion.Conjugate(Quaternion.CreateFromYawPitchRoll(ViewController.YawPitch(f.HeadOrientation).Yaw, 0, 0)) * f.HeadOrientation;
        Assert.Equal(pitch, ViewController.YawPitch(error).Pitch * 180 / MathF.PI, 0.3f);
    }

    [Fact]
    public void Steady_pose_waits_until_the_head_stops()
    {
        var s = new SteadyPose();
        for (int i = 0; i < 100; i++) Assert.Null(s.Add(Quaternion.Identity, 0.3f, 0.01));
        Quaternion? got = null;
        var target = Quaternion.CreateFromYawPitchRoll(0.2f, 0, 0);
        for (int i = 0; i < 60 && got is null; i++) got = s.Add(i % 2 == 0 ? target : Quaternion.Negate(target), 0.01f, 0.01);
        Assert.NotNull(got);
        Assert.Equal(0.2f, ViewController.YawPitch(got.Value).Yaw, 0.001f);
    }

    [Fact]
    public void Broken_adjustments_do_nothing()
    {
        Assert.Equal(SensorAdjustment.None, default(SensorAdjustment).Normalized());
        Assert.Equal(SensorAdjustment.None, new SensorAdjustment(float.NaN, float.PositiveInfinity).Normalized());
        Assert.Equal(1, new SensorAdjustment(1.5f, 2).Normalized().YawScale);
    }

    [Fact]
    public void Drift_is_reported_per_minute()
    {
        Assert.Equal(1, CalibrationMath.Drift(Math.PI / 180 / 2, 30).Value, 0.001);
        Assert.False(CalibrationMath.Drift(Math.PI / 180 / 2, 30).Good);
        Assert.True(CalibrationMath.Drift(0.0005, 60).Good);
    }

    /// <summary>Очки без железа: отчёты ходят через очереди, как по USB.</summary>
    private sealed class PipeGlasses : HidGlasses
    {
        public readonly System.Collections.Concurrent.BlockingCollection<byte[]> In = [];
        public readonly List<ushort> Sent = [];
        public PipeGlasses() : base(0x1201, default, SensorAdjustment.None) => Start();
        protected override int ReadReport(byte[] buffer)
        {
            if (!In.TryTake(out var r, Timeout.Infinite)) throw new IOException("закрыто");
            r.CopyTo(buffer, 0);
            return r.Length;
        }
        protected override Task WriteReportAsync(byte[] report)
        {
            Assert.True(VitureProtocol.TryParse(report, out var f));
            lock (Sent) Sent.Add(f.MessageId);
            // 500 Гц очки отклоняют, 240 принимают.
            byte status = (byte)(f.MessageId == VitureProtocol.ImuControl && f.Payload is [2, 4] ? 1 : 0);
            In.Add(VitureProtocol.Build((ushort)(f.MessageId + VitureProtocol.ReplyOffset), status, 5));
            return Task.CompletedTask;
        }
        protected override void CloseReports() => In.CompleteAdding();
    }

    [Fact]
    public async Task Shared_hid_code_talks_to_glasses_without_windows()
    {
        using var g = new PipeGlasses();
        Assert.Equal(5, await g.GetAsync(VitureProtocol.GetBrightness));
        Assert.True(await g.StartImuAsync(4));
        Assert.True(g.ImuRunning);
        lock (g.Sent) Assert.Equal(2, g.Sent.Count(id => id == VitureProtocol.ImuControl));
        int reported = -1;
        g.Reported += (id, v) => { if (id == VitureProtocol.ReportBrightness) reported = v; };
        g.In.Add(VitureProtocol.Build(VitureProtocol.ReportBrightness, 7));
        for (int i = 0; i < 100 && reported < 0; i++) await Task.Delay(5);
        Assert.Equal(7, reported);
        Assert.True(await g.AdjustAsync(new(1.01f, 2)));
        Assert.Equal(new SensorAdjustment(1.01f, 2), g.Adjustment);
    }
}
