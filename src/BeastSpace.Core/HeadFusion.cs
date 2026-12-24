using System.Numerics;

namespace BeastSpace.Core;

/// <summary>
/// Слияние гироскопа и акселерометра (фильтр Махони). Ориентация переводит вектор из системы головы в мировую:
/// X вправо, Y вверх, Z назад. Наклон держит гравитация, курс — гироскоп с автоматической оценкой смещения.
/// </summary>
public sealed class HeadFusion
{
    private const float StillGyro = 0.02f;
    private const float StillSeconds = 1.0f;
    private Vector3 _stillSum;
    private Vector3 _stillMin, _stillMax;
    private int _stillCount;
    private float _stillTime;
    private long _lastNs;
    private bool _hasLast, _aligned;

    public Quaternion Orientation { get; private set; } = Quaternion.Identity;
    public Vector3 AngularVelocity { get; private set; }
    public Vector3 GyroBias { get; set; }
    public bool BiasReady { get; private set; }
    public float TiltGain { get; set; } = 0.6f;
    /// <summary>Скорость головы (рад/с), при которой поправка наклона по акселерометру ослаблена вдвое.</summary>
    private const float TiltFade = 0.1f;
    public long Samples { get; private set; }

    /// <summary>Сбрасывает ориентацию, оставляя накопленную калибровку гироскопа.</summary>
    public void Reset()
    {
        Orientation = Quaternion.Identity;
        _aligned = _hasLast = false;
        ClearStill();
    }

    /// <summary>Забывает калибровку: следующая секунда покоя задаст новое смещение.</summary>
    public void Recalibrate()
    {
        BiasReady = false;
        GyroBias = Vector3.Zero;
        ClearStill();
    }

    public void Update(in ImuSample s, float nominalDt)
    {
        float dt = _hasLast ? (s.TimestampNs - _lastNs) * 1e-9f : nominalDt;
        if (dt is < 0.0002f or > 0.05f) dt = nominalDt;
        _lastNs = s.TimestampNs;
        _hasLast = true;
        Samples++;

        TrackStillness(s, dt);
        var w = s.Gyro - GyroBias;
        AngularVelocity = w;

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

    private void TrackStillness(in ImuSample s, float dt)
    {
        if (_stillCount == 0) { _stillMin = _stillMax = s.Gyro; }
        _stillMin = Vector3.Min(_stillMin, s.Gyro);
        _stillMax = Vector3.Max(_stillMax, s.Gyro);
        var spread = _stillMax - _stillMin;
        float residual = (s.Gyro - GyroBias).Length();
        bool moving = MathF.Max(spread.X, MathF.Max(spread.Y, spread.Z)) > StillGyro * 2
            || residual > (BiasReady ? StillGyro : 0.15f);
        if (moving) { ClearStill(); return; }
        _stillSum += s.Gyro;
        _stillCount++;
        _stillTime += dt;
        if (_stillTime < StillSeconds) return;
        var mean = _stillSum / _stillCount;
        GyroBias = BiasReady ? Vector3.Lerp(GyroBias, mean, 0.2f) : mean;
        BiasReady = true;
        ClearStill();
    }

    private void ClearStill() { _stillSum = Vector3.Zero; _stillCount = 0; _stillTime = 0; }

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
        float lag = 2 * MathF.Acos(Math.Min(1f, MathF.Abs(Quaternion.Dot(_value, pose))));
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
