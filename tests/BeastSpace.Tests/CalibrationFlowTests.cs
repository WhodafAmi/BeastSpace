using System.Diagnostics;
using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;
using Xunit;

namespace BeastSpace.Tests;

/// <summary>Весь мастер на имитации: «человек» поворачивает голову как велят, датчик врёт, результат сверяется с заложенным.</summary>
public class CalibrationFlowTests
{
    private const float Deg = MathF.PI / 180;

    /// <summary>Очки на голове человека. Настоящая поза картинки известна, датчик ошибается в масштабе, наклоне и уводе.</summary>
    private sealed class Rig(float gain, float mountDeg, float driftDegPerSecond, double fov, double distance) : GlassesLink, ICalibrationStage
    {
        private readonly HeadFusion _fusion = new();
        private readonly Random _random = new(5);
        private readonly Quaternion _mount = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, mountDeg * Deg);
        private float _yaw, _roll;
        private long _ns;
        private PatternKind _shown;
        private int _turns, _misses;
        private Task _settle = Task.CompletedTask;
        public List<string> Said { get; } = [];
        public bool Knows { get; init; } = true;
        public bool Sloppy { get; init; }

        /// <summary>Доводит настоящую голову до угла за время seconds и подаёт датчику то, что он увидел бы.</summary>
        private void Move(float yaw, float roll, float seconds)
        {
            const float dt = 1f / 500;
            int n = (int)(seconds / dt);
            float fromYaw = _yaw, fromRoll = _roll;
            for (int i = 1; i <= n; i++)
            {
                var before = Head;
                (_yaw, _roll) = (fromYaw + (yaw - fromYaw) * i / n, fromRoll + (roll - fromRoll) * i / n);
                var after = Head;
                var d = Quaternion.Conjugate(before) * after;
                if (d.W < 0) d = -d;
                var rate = Vector3.Transform(new Vector3(d.X, d.Y, d.Z) * 2 / dt, _mount) * new Vector3(1, gain, 1) + new Vector3(0, driftDegPerSecond * Deg, 0);
                _ns += 2_000_000;
                _fusion.Update(new(_ns, rate, Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(after * Quaternion.Conjugate(_mount))), 30), dt);
            }
        }

        private Quaternion Head => Quaternion.CreateFromYawPitchRoll(_yaw, 0, _roll);

        public void Say(string title, string text) => Said.Add(title);
        public void Progress(string text) { }
        public void Show(PatternKind pattern) => _shown = pattern;

        public async Task PressAsync(CancellationToken cancel)
        {
            await Task.Delay(5, cancel);
            float shake = Sloppy ? (_misses++ % 2 == 0 ? 3 : -1) * Deg : (_random.NextSingle() - 0.5f) * 0.2f * Deg;
            switch (_shown)
            {
                case PatternKind.Center when Said[^1] != "Полный оборот":
                    float target = _turns++ == 0 ? 360 * Deg : 0;
                    float start = _yaw;
                    // Поворот отдаём частями: мастер следит за ним на ходу.
                    for (int i = 1; i <= 12; i++) { Move(start + (target - start) * i / 12, 0, 0.8f); await Task.Delay(25, cancel); }
                    Move(target + shake, 0, 0.1f);
                    break;
                case PatternKind.LeftLine: Move(-HalfTurn() + shake, 0, 0.5f); break;
                case PatternKind.RightLine: Move(HalfTurn() + shake, 0, 0.5f); break;
                case PatternKind.Level: Move(_yaw, 8 * Deg, 0.3f); Move(_yaw, shake, 0.3f); break;
            }
            // Стоит неподвижно, гравитация успевает выправить наклон.
            Move(_yaw, _roll, 3);
        }

        /// <summary>На сколько повернуть голову, чтобы предмет оказался на линии: обычная геометрия, без формул мастера.</summary>
        private float HalfTurn()
        {
            double tan = ScreenGeometry.TanHalfHorizontal(fov) * CalibrationPattern.Line, neck = -ScreenGeometry.NeckToEyes.Z, low = 0, high = 1;
            for (int i = 0; i < 50; i++)
            {
                double a = (low + high) / 2, x = neck * Math.Sin(a), z = distance + neck - neck * Math.Cos(a);
                if (Math.Tan(a + Math.Atan2(x, z)) < tan) low = a; else high = a;
            }
            return (float)low;
        }

        public Quaternion Seen => _fusion.HeadOrientation;
        public void Rest(float seconds) => Move(_yaw, _roll, seconds);
        public override HeadPose Pose => new(_fusion.HeadOrientation, _fusion.HeadVelocity, Stopwatch.GetTimestamp(), true);
        public override int ProductId => 0x1201;
        public override double ImuRate => 500;
        public override bool ImuRunning => true;
        public override float Temperature => 30;
        public override bool BiasReady => _fusion.BiasReady;
        public override Vector3 GyroBias => _fusion.GyroBias;
        public override SensorAdjustment? Adjustment => Knows ? _fusion.Adjustment : null;
        public override Task<bool> AdjustAsync(SensorAdjustment a) { _fusion.Adjustment = a; return Task.FromResult(Knows); }
        public override void Recalibrate() { _fusion.Recalibrate(); _settle = Task.Run(() => { Thread.Sleep(80); Rest(6); }); }
        public override Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800) => Task.FromResult<VitureFrame?>(null);
        public override Task<bool> StartImuAsync(int rateCode) => Task.FromResult(true);
        public override void Dispose() { }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Whole_wizard_recovers_what_is_wrong_with_the_glasses()
    {
        var rig = new Rig(gain: 1.021f, mountDeg: 2.5f, driftDegPerSecond: 0.4f, fov: 56.4, distance: 2.5);
        var flow = new CalibrationFlow(rig, rig) { CheckSeconds = 1 };

        Assert.False((await flow.TurnAsync(Cancel)).Good);
        var gyro = await flow.GyroAsync(Cancel);
        Assert.True(gyro.Good, gyro.Text);

        var level = await flow.LevelAsync(Cancel);
        Assert.True(level.Good, level.Text);
        Assert.Equal(2.5, level.Value, 0.2);

        var turn = await flow.TurnAsync(Cancel);
        Assert.True(turn.Good, turn.Text);
        Assert.Equal(1 / 1.021, turn.Value, 0.0015);

        var view = await flow.ViewAsync(2.5, Cancel);
        Assert.True(view.Good, view.Text);
        Assert.Equal(56.4, view.Value, 0.5);

        // Повтор на уже исправленных очках ничего не должен менять.
        rig.Said.Clear();
        var again = await flow.LevelAsync(Cancel);
        Assert.Equal(level.Value, again.Value, 0.25);
    }

    [Fact]
    public async Task Careless_measurements_are_refused_and_change_nothing()
    {
        var rig = new Rig(1, 0, 0, 58, 2) { Sloppy = true };
        rig.Rest(6);
        var flow = new CalibrationFlow(rig, rig) { CheckSeconds = 1 };
        Assert.False((await flow.LevelAsync(Cancel)).Good);
        Assert.Equal(SensorAdjustment.None, rig.Adjustment);
    }

    [Fact]
    public async Task Old_host_is_reported_instead_of_a_false_success()
    {
        var rig = new Rig(1, 0, 0, 58, 2) { Knows = false };
        rig.Rest(6);
        var flow = new CalibrationFlow(rig, rig);
        var r = await flow.LevelAsync(Cancel);
        Assert.False(r.Good);
        Assert.Contains("обновите", r.Text);
    }

    [Fact]
    public void Two_turns_cancel_the_drift()
    {
        double drift = 0.02, turn = 2 * Math.PI * 1.02;
        var m = CalibrationMath.YawScale(turn + drift, -turn + drift, 1);
        Assert.True(m.Good);
        Assert.Equal(1 / 1.02, m.Value, 1e-6);
        Assert.False(CalibrationMath.YawScale(turn, turn, 1).Good);
        Assert.False(CalibrationMath.YawScale(turn + 0.06, -turn + 0.06, 1).Good);
    }

    [Fact]
    public void Twist_does_not_depend_on_how_the_glasses_lie()
    {
        foreach (float pitch in new[] { 0f, 0.7f, -MathF.PI / 2 })
        {
            var from = Quaternion.CreateFromYawPitchRoll(0.3f, pitch, 0.4f);
            var to = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.01f) * from;
            Assert.Equal(0.01, CalibrationMath.Twist(from, to), 1e-5);
        }
    }

    [Fact]
    public void Stereo_content_gives_each_eye_its_half()
    {
        Assert.Equal(new Vector4(0.5f, 1, 0, 0), StereoContent.Part(ScreenContent.SideBySide, 0, false));
        Assert.Equal(new Vector4(0.5f, 1, 0.5f, 0), StereoContent.Part(ScreenContent.SideBySide, 1, false));
        Assert.Equal(new Vector4(1, 0.5f, 0, 0.5f), StereoContent.Part(ScreenContent.OverUnder, 0, true));
        Assert.Equal(new Vector4(1, 1, 0, 0), StereoContent.Part(ScreenContent.Flat, 1, true));
        var wide = new ScreenConfig { Width = 3840, Height = 1080, Content = ScreenContent.WideSideBySide };
        Assert.Equal(16.0 / 9, wide.Aspect, 3);
        wide.SetPixelPerfect(58);
        Assert.Equal(1, wide.TexelsPerPixel(58), 2);
        Assert.Equal(0.25f, StereoContent.ToSource(wide, new(0.5f, 0.5f)).X);
    }

    [Fact]
    public void Old_profiles_open_with_new_defaults()
    {
        var c = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("""{"Workspaces":[{"Name":"а","BackgroundBrightness":-5,"BackgroundImage":null,"Screens":[{"Width":1920,"Height":1080}]}],"Glasses":{"FlatMode":58,"Calibrated":null}}""", ConfigStore.Json)!;
        c.Normalize();
        Assert.Equal(SpaceBackground.None, c.Workspaces[0].Background);
        Assert.Equal(5, c.Workspaces[0].BackgroundBrightness);
        Assert.Equal(ScreenContent.Flat, c.Workspaces[0].Screens[0].Content);
        Assert.Equal(0x33, c.Glasses.FlatMode);
        Assert.Empty(c.Glasses.Calibrated);
        Assert.Contains(c.Hotkeys, h => h.Action == HotkeyAction.Content3D);
    }
}
