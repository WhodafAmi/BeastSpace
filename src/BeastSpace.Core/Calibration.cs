using System.Numerics;

namespace BeastSpace.Core;

/// <summary>Поправки к датчику, измеренные мастером калибровки.</summary>
/// <param name="YawScale">Во сколько раз поворот вокруг вертикали больше, чем показывает гироскоп.</param>
/// <param name="RollDeg">На сколько градусов датчик повёрнут относительно картинки вокруг оси взгляда.</param>
public readonly record struct SensorAdjustment(float YawScale, float RollDeg)
{
    public static readonly SensorAdjustment None = new(1, 0);
    /// <summary>Больше датчики не ошибаются: такое значение — ошибка измерения.</summary>
    public const float MaxScaleError = 0.08f, MaxRollDeg = 10;

    public Quaternion Mount => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, RollDeg * MathF.PI / 180);

    public SensorAdjustment Normalized() => new(
        float.IsFinite(YawScale) && MathF.Abs(YawScale - 1) <= MaxScaleError ? YawScale : 1,
        float.IsFinite(RollDeg) ? Math.Clamp(RollDeg, -MaxRollDeg, MaxRollDeg) : 0);
}

/// <summary>Копит поворот вокруг вертикали без обрыва на 180 градусах.</summary>
public sealed class TurnMeter
{
    private float _last;
    private bool _has;
    /// <summary>Радианы, влево — плюс.</summary>
    public double Angle { get; private set; }

    public void Add(Quaternion head)
    {
        // Когда смотрят почти вертикально, направление взгляда по горизонтали не определено.
        var f = Vector3.Transform(-Vector3.UnitZ, head);
        if (f.X * f.X + f.Z * f.Z < 0.03f) return;
        float yaw = ViewController.YawPitch(head).Yaw;
        if (_has) Angle += MathF.IEEERemainder(yaw - _last, 2 * MathF.PI);
        _last = yaw;
        _has = true;
    }
}

/// <summary>Итог шага калибровки: число и можно ли ему верить.</summary>
public readonly record struct Measured(double Value, bool Good, string Text);

/// <summary>Вычисления мастера калибровки. Всё измеряется самими датчиками очков, на глаз человек только совмещает линии.</summary>
public static class CalibrationMath
{
    /// <summary>
    /// Полный оборот на стуле: человек встаёт на ту же отметку, поэтому настоящий угол известен точно, а гироскоп показал measured.
    /// </summary>
    /// <param name="scale">Масштаб, с которым угол измерен.</param>
    public static Measured YawScale(double measured, float scale)
    {
        double degrees = measured * 180 / Math.PI, turns = Math.Round(degrees / 360);
        if (turns == 0) return new(scale, false, $"Нужен полный оборот, а получилось {Math.Abs(degrees):F0}°. Повторите.");
        double error = Math.Abs(degrees) - Math.Abs(turns) * 360, next = scale * (turns * 360 / degrees);
        if (Math.Abs(next - 1) > SensorAdjustment.MaxScaleError) return new(scale, false, $"Расхождение {error:+0.0;-0.0}° слишком велико: похоже, очки остановились не на отметке. Повторите.");
        return new(next, true, $"Очки насчитали {Math.Abs(degrees):F1}° вместо {Math.Abs(turns) * 360:F0}°.");
    }

    /// <summary>
    /// Оборот туда и оборот обратно. Увод за это время прибавляется к одному и вычитается из другого, поэтому в среднем он пропадает,
    /// а расхождение между ними показывает, насколько измерению можно верить.
    /// </summary>
    public static Measured YawScale(double there, double back, float scale)
    {
        var (a, b) = (YawScale(there, scale), YawScale(back, scale));
        if (!a.Good) return a;
        if (!b.Good) return b;
        if (there * back > 0) return new(scale, false, "Второй оборот нужен в обратную сторону. Повторите.");
        double apart = Math.Abs(Math.Abs(there) - Math.Abs(back)) * 180 / Math.PI;
        if (apart > MaxTurnSpread) return new(scale, false, $"Обороты расходятся на {apart:F1}°: линия вернулась не на отметку или уходит гироскоп. Повторите.");
        double mean = (Math.Abs(there) + Math.Abs(back)) / 2, next = scale * 2 * Math.PI * Math.Round(mean / (2 * Math.PI)) / mean;
        return new(next, true, $"За оборот экраны уезжали на {Math.Abs(mean * 180 / Math.PI - 360 * Math.Round(mean / (2 * Math.PI))):F1}°, теперь это исправлено. Два оборота сошлись до {apart:F1}°.");
    }

    public const double MaxTurnSpread = 3;

    /// <summary>Поворот вокруг вертикали между двумя позами, рад. В отличие от курса определён и тогда, когда очки лежат как попало.</summary>
    public static double Twist(Quaternion from, Quaternion to)
    {
        var d = to * Quaternion.Conjugate(from);
        return Math.IEEERemainder(2 * Math.Atan2(d.Y, d.W), 2 * Math.PI);
    }

    /// <summary>Сводит измерения наклона горизонта.</summary>
    public static Measured RollResult(IReadOnlyList<double> seen, float current)
    {
        if (seen.Count == 0) return new(current, false, "Измерений ещё нет.");
        double mean = seen.Average(), spread = seen.Max() - seen.Min(), next = current - mean;
        if (Math.Abs(next) > SensorAdjustment.MaxRollDeg) return new(current, false, $"Наклон {next:F1}° слишком велик. Держите линию вровень с горизонтальным краем и повторите.");
        return spread > 1 ? new(current, false, $"Измерения расходятся на {spread:F1}°. Повторите, не торопясь.") : new(next, true, $"Датчик наклонён на {next:F1}° относительно картинки, разброс {spread:F1}°.");
    }

    /// <summary>
    /// Поле зрения по повороту: предмет совместили сначала с левой линией, потом с правой. Угол между линиями равен повороту головы,
    /// но глаза находятся впереди оси шеи и при повороте сами сдвигаются — на близкий предмет это заметно влияет.
    /// </summary>
    /// <param name="turn">Поворот между двумя совмещениями, рад.</param>
    /// <param name="line">Где стоят линии: доля половины ширины картинки.</param>
    /// <param name="distance">До предмета, м.</param>
    /// <returns>Диагональ поля зрения панели 16:10, градусы.</returns>
    public static double FovDiagonal(double turn, double line, double distance)
    {
        double a = Math.Abs(turn) / 2, neck = -ScreenGeometry.NeckToEyes.Z;
        double seen = a + Math.Atan2(neck * Math.Sin(a), distance + neck - neck * Math.Cos(a));
        double tanX = Math.Tan(seen) / line;
        return Math.Atan(tanX * Math.Sqrt(16 * 16 + 10 * 10) / 16) * 360 / Math.PI;
    }

    /// <summary>Сводит несколько измерений поля зрения: берёт середину и смотрит, насколько они согласны.</summary>
    public static Measured FovResult(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return new(0, false, "Измерений ещё нет.");
        var sorted = values.Order().ToArray();
        double middle = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        if (middle is < 40 or > 80) return new(middle, false, $"{middle:F1}° — такого у Beast не бывает. Проверьте, что совмещали один и тот же предмет.");
        double spread = sorted[^1] - sorted[0];
        if (values.Count < 3) return new(middle, false, $"{middle:F1}°, измерение {values.Count} из 3.");
        return spread > 1.5 ? new(middle, false, $"Измерения расходятся на {spread:F1}°. Сделайте ещё одно, не торопясь.") : new(middle, true, $"{middle:F1}°, разброс {spread:F1}°.");
    }

    /// <summary>Человек держит линию вровень с настоящим горизонтом: наклон, который при этом видит датчик, — наклон самого датчика.</summary>
    public static float RollOf(Quaternion head)
    {
        // Наклон вокруг оси взгляда относительно вертикали, а не по углам Эйлера: он верен и когда смотрят чуть вверх или вниз.
        var up = Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(head));
        return MathF.Atan2(up.X, up.Y) * 180 / MathF.PI;
    }

    /// <summary>Во сколько градусов в минуту обошёлся увод за время проверки.</summary>
    public static Measured Drift(double turn, double seconds)
    {
        double rate = Math.Abs(turn) * 180 / Math.PI / Math.Max(1, seconds) * 60;
        return new(rate, rate < 0.5, $"{rate:F2}° в минуту — {(rate < 0.2 ? "отлично" : rate < 0.5 ? "хорошо" : "много: оставьте очки на столе ещё на полминуты и повторите")}.");
    }
}

/// <summary>Собирает позу, пока голова неподвижна: дрожь рук и шеи усредняется.</summary>
public sealed class SteadyPose
{
    public const double Seconds = 0.4;
    /// <summary>Быстрее голова движется — ждём (рад/с, около 3 градусов в секунду).</summary>
    public const float StillSpeed = 0.05f;
    private Quaternion _sum;
    private long _count;
    private double _time;

    /// <returns>Средняя поза, когда набралось достаточно спокойного времени.</returns>
    public Quaternion? Add(Quaternion head, float speed, double dt)
    {
        if (speed > StillSpeed) { _sum = default; _count = 0; _time = 0; return null; }
        if (_count > 0 && Quaternion.Dot(_sum, head) < 0) head = Quaternion.Negate(head);
        _sum += head;
        _count++;
        _time += dt;
        return _time >= Seconds ? Quaternion.Normalize(_sum) : null;
    }
}
