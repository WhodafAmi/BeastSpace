using System.Numerics;

namespace BeastSpace.Core;

/// <summary>
/// Слияние гироскопа и акселерометра (фильтр Махони). Ориентация переводит вектор из системы головы в мировую:
/// X вправо, Y вверх, Z назад. Наклон держит гравитация, курс — гироскоп с автоматической оценкой смещения.
/// </summary>
public sealed class HeadFusion
{
    private readonly GyroBiasEstimator _bias = new();
    private Vector3 _lastGyro;
    private long _lastNs;
    private bool _hasLast, _aligned;

    public Quaternion Orientation { get; private set; } = Quaternion.Identity;
    public Vector3 AngularVelocity { get; private set; }
    /// <summary>Смещение гироскопа. Записанное значение — калибровка прошлого запуска: с неё начинают и дальше уточняют.</summary>
    public Vector3 GyroBias { get => _bias.Value; set => _bias.Restore(value); }
    public bool BiasReady => _bias.Ready;
    /// <summary>Поправки мастера калибровки: масштаб поворота и наклон датчика относительно картинки.</summary>
    public SensorAdjustment Adjustment { get => _adjustment; set => _adjustment = value.Normalized(); }
    private SensorAdjustment _adjustment = SensorAdjustment.None;
    /// <summary>Поза картинки в очках: датчик закреплён в оправе чуть косо относительно экранов.</summary>
    public Quaternion HeadOrientation => _adjustment.RollDeg == 0 ? Orientation : Quaternion.Normalize(Orientation * _adjustment.Mount);
    public Vector3 HeadVelocity => _adjustment.RollDeg == 0 ? AngularVelocity : Vector3.Transform(AngularVelocity, Quaternion.Conjugate(_adjustment.Mount));
    /// <summary>Полная калибровка с поправкой на нагрев — её и хранят между запусками.</summary>
    public GyroCalibration Calibration { get => _bias.Calibration; set => _bias.Restore(value); }
    public float TiltGain { get; set; } = 0.6f;
    /// <summary>Скорость головы (рад/с), при которой поправка наклона по акселерометру ослаблена вдвое.</summary>
    private const float TiltFade = 0.1f;
    public long Samples { get; private set; }

    /// <summary>Сбрасывает ориентацию, оставляя накопленную калибровку гироскопа.</summary>
    public void Reset()
    {
        Orientation = Quaternion.Identity;
        _aligned = _hasLast = false;
        _bias.ClearWindow();
    }

    /// <summary>Забывает калибровку: следующая секунда покоя задаст новое смещение.</summary>
    public void Recalibrate() => _bias.Forget();

    public void Update(in ImuSample s, float nominalDt)
    {
        float dt = _hasLast ? (s.TimestampNs - _lastNs) * 1e-9f : nominalDt;
        // Изредка отсчёт приходит с временем раньше предыдущего: этот промежуток уже учтён, второй раз его считать нельзя.
        if (dt is <= 0 and > -0.05f) return;
        // Пропуск в потоке не повод терять поворот: берём среднюю скорость до и после него.
        bool gap = dt is > 0.05f and < 0.5f;
        if (!gap && dt is < 0.0002f or >= 0.5f) dt = nominalDt;
        var gyro = gap ? (s.Gyro + _lastGyro) / 2 : s.Gyro;
        _lastNs = s.TimestampNs;
        _lastGyro = s.Gyro;
        _hasLast = true;
        Samples++;

        if (gap) _bias.ClearWindow();
        else _bias.Add(s.Gyro, s.Accel, s.TemperatureC, dt);
        var scale = new Vector3(1, _adjustment.YawScale, 1);
        var w = (gyro - GyroBias) * scale;
        AngularVelocity = (s.Gyro - GyroBias) * scale;

        float g = s.Accel.Length();
        if (!_aligned && g is > 0.8f and < 1.2f)
        {
            Orientation = ShortestArc(Vector3.Normalize(s.Accel), Vector3.UnitY);
            _aligned = true;
        }

        // Доверяем акселерометру, только когда он показывает чистую гравитацию.
        float trust = Math.Clamp(1f - MathF.Abs(g - 1f) / 0.15f, 0f, 1f);
        if (trust > 0f)
        {
            var upInHead = Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(Orientation));
            // На ходу акселерометр чувствует и само движение головы: поправка тянула бы горизонт вслед за ней,
            // и экраны «плыли» бы. Поэтому исправляем наклон в основном тогда, когда голова почти стоит.
            float moving = w.Length() / TiltFade;
            w += Vector3.Cross(s.Accel / g, upInHead) * (TiltGain * trust / (1 + moving * moving));
        }
        Orientation = Quaternion.Normalize(Orientation * FromRotationVector(w * dt));
    }

    /// <summary>Прогноз ориентации на заданное число секунд вперёд.</summary>
    public static Quaternion Predict(Quaternion q, Vector3 angularVelocity, float seconds) =>
        Quaternion.Normalize(q * FromRotationVector(angularVelocity * seconds));

    /// <summary>
    /// На сколько секунд вперёд предсказывать при такой скорости головы (рад/с). Пока голова неподвижна,
    /// прогноз только усиливал бы дрожь датчика, поэтому он включается от 0,3 до 2 градусов в секунду.
    /// Позже включать нельзя: на медленном повороте экраны тянулись бы за головой.
    /// </summary>
    public static float Lead(float speed, float seconds) => seconds * Math.Clamp((speed - 0.005f) / 0.03f, 0f, 1f);

    public static Quaternion FromRotationVector(Vector3 v)
    {
        float angle = v.Length();
        return angle < 1e-9f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(v / angle, angle);
    }

    private static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        float d = Vector3.Dot(from, to);
        if (d > 0.99999f) return Quaternion.Identity;
        if (d < -0.99999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, to)), MathF.Acos(d));
    }
}

public enum FollowMode { Anchored, SmoothFollow, HeadLocked }

/// <summary>
/// Сглаживание дрожания: чем быстрее движение, тем выше частота среза. Отставание от головы вдобавок ограничено
/// долями градуса — иначе экраны двигались бы вместе с ней и догоняли своё место после поворота.
/// </summary>
public sealed class PoseSmoother
{
    private Quaternion _value = Quaternion.Identity;
    private bool _has;

    /// <summary>Наибольшее отставание при сглаживании 100 %: около двух точек панели.</summary>
    public const float MaxLagDeg = 0.05f;

    public void Reset() => _has = false;

    public Quaternion Update(Quaternion pose, float smoothing, float speedRad, float dt)
    {
        if (!_has || smoothing <= 0) { _value = pose; _has = true; return pose; }
        float cutoff = 1f + (1f - smoothing) * 14f + speedRad * 60f;
        _value = Quaternion.Normalize(Quaternion.Slerp(_value, pose, 1f - MathF.Exp(-2f * MathF.PI * cutoff * dt)));
        // Для малых углов dot округляется до 1 раньше, чем достигается порог в пикселях.
        var delta = Quaternion.Conjugate(_value) * pose;
        float lag = 2 * MathF.Atan2(new Vector3(delta.X, delta.Y, delta.Z).Length(), MathF.Abs(delta.W));
        float limit = smoothing * MaxLagDeg * MathF.PI / 180;
        if (lag > limit) _value = Quaternion.Normalize(Quaternion.Slerp(_value, pose, 1 - limit / lag));
        return _value;
    }
}

/// <summary>Превращает сырую ориентацию в положение камеры: центрирование, сглаживание, режимы следования.</summary>
public sealed class ViewController
{
    private Quaternion _reference = Quaternion.Identity;
    private readonly PoseSmoother _smoother = new();
    private bool _following;

    public FollowMode Mode { get; set; }
    /// <summary>0 — без сглаживания, 1 — максимальное.</summary>
    public float Smoothing { get; set; } = 0.3f;
    public float FollowThresholdDeg { get; set; } = 18;
    public float FollowSpeed { get; set; } = 3;
    public bool LockRoll { get; set; }
    public Quaternion Reference => _reference;

    public void Recenter(Quaternion head, bool includePitch)
    {
        var (yaw, pitch) = YawPitch(head);
        _reference = Quaternion.CreateFromYawPitchRoll(yaw, includePitch ? pitch : 0, 0);
        _smoother.Reset();
        _following = false;
    }

    /// <summary>Датчик начал отсчёт заново: центр поворачивается вместе с ним, и экраны остаются там, где были.</summary>
    public void Carry(Quaternion before, Quaternion after)
    {
        var (yaw, pitch) = YawPitch(_reference);
        _reference = Quaternion.CreateFromYawPitchRoll(yaw + YawPitch(after).Yaw - YawPitch(before).Yaw, pitch, 0);
        _smoother.Reset();
    }

    public Quaternion Update(Quaternion head, float speedRad, float dt)
    {
        if (Mode == FollowMode.HeadLocked) return Quaternion.Identity;
        if (Mode == FollowMode.SmoothFollow) Follow(head, dt);

        var view = Quaternion.Normalize(Quaternion.Conjugate(_reference) * head);
        if (LockRoll)
        {
            var (y, p) = YawPitch(view);
            view = Quaternion.CreateFromYawPitchRoll(y, p, 0);
        }
        return _smoother.Update(view, Smoothing, speedRad, dt);
    }

    private void Follow(Quaternion head, float dt)
    {
        var (hy, hp) = YawPitch(head);
        var (ry, rp) = YawPitch(_reference);
        float dy = WrapPi(hy - ry), dp = hp - rp;
        float off = MathF.Sqrt(dy * dy + dp * dp) * 180f / MathF.PI;
        if (off > FollowThresholdDeg) _following = true;
        if (off < 0.5f) _following = false;
        if (!_following) return;
        float k = 1f - MathF.Exp(-FollowSpeed * dt);
        _reference = Quaternion.CreateFromYawPitchRoll(ry + dy * k, rp + dp * k, 0);
    }

    public static (float Yaw, float Pitch) YawPitch(Quaternion q)
    {
        var f = Vector3.Transform(-Vector3.UnitZ, q);
        return (MathF.Atan2(-f.X, -f.Z), MathF.Asin(Math.Clamp(f.Y, -1f, 1f)));
    }

    private static float WrapPi(float a) => MathF.IEEERemainder(a, 2 * MathF.PI);
}
