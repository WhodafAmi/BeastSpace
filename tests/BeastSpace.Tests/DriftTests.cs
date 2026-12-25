using System.Numerics;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

/// <summary>Увод экранов вбок: очки на голове, шум датчика, нагрев и живые движения шеи.</summary>
public class DriftTests
{
    private const float Dt = 1f / 240;
    private static readonly Vector3 Bias = new(-0.0042f, 0.0062f, -0.0099f);

    /// <summary>
    /// Человек работает: переводит взгляд между экранами рывками, а в паузах голова медленно «плывёт».
    /// Возвращает увод курса в градусах по минутам.
    /// </summary>
    private sealed class Wearer(int seed)
    {
        private readonly Random _random = new(seed);
        private Quaternion _truth = Quaternion.Identity;
        private float _yaw, _pitch, _yawTarget, _pitchTarget, _sway, _swayRate, _hold;
        private long _ns;

        private float Normal() => (float)(Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble()));

        public void Table(HeadFusion f, float seconds, float temperature = 30, Vector3? bias = null)
        {
            for (int i = 0; i < seconds / Dt; i++) Feed(f, _truth, bias ?? Bias, temperature);
        }

        public float Wear(HeadFusion f, float seconds, Func<float, float> temperature, Func<float, Vector3>? bias = null)
        {
            for (int i = 0; i < seconds / Dt; i++)
            {
                if ((_hold -= Dt) < 0)
                {
                    _hold = 1.5f + (float)_random.NextDouble() * 10;
                    _yawTarget = (_random.Next(3) - 1) * 0.5f + Normal() * 0.08f;
                    _pitchTarget = Normal() * 0.08f;
                }
                // Рывок к цели — быстрый, остаток доводится медленно, как у настоящей шеи.
                float gap = _yawTarget - _yaw;
                _yaw += gap * Dt * (MathF.Abs(gap) > 0.06f ? 5 : 0.15f);
                _pitch += (_pitchTarget - _pitch) * Dt * 2;
                _swayRate += (-_swayRate * 1.5f - _sway * 0.6f) * Dt + Normal() * 0.006f * MathF.Sqrt(Dt);
                _sway += _swayRate * Dt;
                float t = i * Dt;
                Feed(f, Quaternion.CreateFromYawPitchRoll(_yaw + _sway, _pitch, 0), bias?.Invoke(t) ?? Bias, temperature(t));
            }
            return Yaw(f) - (_yaw + _sway) * 180 / MathF.PI;
        }

        private void Feed(HeadFusion f, Quaternion next, Vector3 bias, float temperature)
        {
            var step = Quaternion.Normalize(Quaternion.Conjugate(_truth) * next);
            if (step.W < 0) step = Quaternion.Negate(step);
            _truth = next;
            _ns += (long)(Dt * 1e9);
            var noise = new Vector3(Normal(), Normal(), Normal());
            f.Update(new ImuSample(_ns, new Vector3(step.X, step.Y, step.Z) * (2 / Dt) + bias + noise * 0.0009f,
                Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(next)) + noise * 0.002f, temperature), Dt);
        }

        private static float Yaw(HeadFusion f) => ViewController.YawPitch(f.Orientation).Yaw * 180 / MathF.PI;
    }

    private static readonly Vector3 PerDegree = new(1e-4f, 1e-4f, -1e-4f);
    /// <summary>За двадцать минут очки греются на 12 градусов.</summary>
    private static float Heat(float t) => 12 * (1 - MathF.Exp(-t / 400));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void After_table_calibration_worn_glasses_keep_screens_in_place_for_half_an_hour(int seed)
    {
        var f = new HeadFusion();
        var w = new Wearer(seed);
        w.Table(f, 6);
        Assert.True(f.BiasReady);
        float start = w.Wear(f, 10, _ => 30);
        float end = w.Wear(f, 1800, _ => 30);
        Assert.True(MathF.Abs(end - start) < 8, $"увод {end - start:F1}° за 30 минут");
        Assert.True(f.BiasReady);
    }

    [Fact]
    public void Two_table_calibrations_teach_the_heating_correction()
    {
        // Первый сеанс: калибровка холодных очков, работа, горячие очки на столе. Второй начинается с холодных на голове.
        var first = new HeadFusion();
        var w = new Wearer(4);
        w.Table(first, 6);
        w.Wear(first, 1800, t => 30 + Heat(t), t => Bias + PerDegree * Heat(t));
        w.Table(first, 15, 42, Bias + PerDegree * 12);
        Assert.True(first.BiasReady);

        var saved = System.Text.Json.JsonSerializer.Deserialize<SavedGyro>(System.Text.Json.JsonSerializer.Serialize(SavedGyro.From(first.Calibration)));
        var second = new HeadFusion { Calibration = saved!.Read()!.Value };
        var again = new Wearer(5);
        float start = again.Wear(second, 60, _ => 30);
        float end = again.Wear(second, 1800, t => 30 + Heat(t), t => Bias + PerDegree * Heat(t));
        Assert.True(second.BiasReady);
        Assert.True(MathF.Abs(end - start) < 15, $"увод {end - start:F1}° за 30 минут");
    }

    [Fact]
    public void Heated_glasses_without_correction_ask_for_calibration()
    {
        var f = new HeadFusion();
        var w = new Wearer(6);
        w.Table(f, 6);
        w.Wear(f, 1200, t => 30 + Heat(t), t => Bias + PerDegree * Heat(t));
        Assert.False(f.BiasReady);
        w.Table(f, 15, 42, Bias + PerDegree * 12);
        Assert.True(f.BiasReady);
    }

    [Fact]
    public void Head_never_passes_for_a_table()
    {
        var f = new HeadFusion();
        new Wearer(7).Wear(f, 1200, _ => 30);
        Assert.False(f.BiasReady);
    }

    [Fact]
    public void Wrong_saved_calibration_is_fixed_on_the_table()
    {
        var f = new HeadFusion { Calibration = new(new(0.05f, 0.04f, 0.03f), default, 30, 1e-4f, 1e-5f, true) };
        new Wearer(8).Table(f, 20);
        Assert.True((f.GyroBias - Bias).Length() < 3e-4f, $"ошибка {(f.GyroBias - Bias).Length()}");
    }

    [Fact]
    public void Broken_saved_calibration_is_ignored()
    {
        Assert.Null(new SavedGyro { Bias = [1, 2] }.Read());
        Assert.Null(new SavedGyro { Bias = [float.NaN, 0, 0] }.Read());
        Assert.Null(new SavedGyro { Error = 5 }.Read());
        Assert.False(new GlassesConfig { Gyro = new SavedGyro { Bias = [9, 0, 0] } }.Calibration.Measured);
    }

    [Fact]
    public void Late_and_lost_samples_do_not_turn_the_picture()
    {
        // Поворот на 0,5 рад/с: один отсчёт приходит с прошлым временем, ещё 0,2 с потеряны.
        var f = new HeadFusion();
        long ms = 0;
        float Turn(long at) { f.Update(new ImuSample(at * 1_000_000, new Vector3(0, 0.5f, 0), Vector3.UnitY, 30), 0.004f); return ViewController.YawPitch(f.Orientation).Yaw; }
        for (; ms < 1000; ms += 4) Turn(ms);
        float before = Turn(ms);
        Assert.Equal(before, Turn(ms - 2), 1e-6f);
        Assert.Equal(before + 0.1f, Turn(ms + 200), 0.002f);
    }
}
