using System.Numerics;

namespace BeastSpace.Core;

/// <summary>Калибровка гироскопа, которую хранят между запусками. Скорости в рад/с.</summary>
/// <param name="Bias">Смещение при температуре <paramref name="Temperature"/>.</param>
/// <param name="PerDegree">На сколько смещение меняется с каждым градусом нагрева.</param>
/// <param name="Measured">Снята с неподвижных очков, а не угадана на голове.</param>
public readonly record struct GyroCalibration(Vector3 Bias, Vector3 PerDegree, float Temperature, float Error, float PerDegreeError, bool Measured);

/// <summary>
/// Смещение гироскопа — скорость, которую он показывает в покое. Курс больше ничем не поправляется,
/// поэтому ошибка здесь и есть увод экранов вбок.
/// Точно измерить смещение можно только на неподвижных очках: на голове медленный поворот шеи выглядит так же.
/// Поэтому работает эталон, снятый на столе, а два эталона при разном нагреве дают поправку на температуру.
/// Пока эталона нет, смещение угадывается по спокойным секундам на голове.
/// </summary>
public sealed class GyroBiasEstimator
{
    private const float WindowSeconds = 1;
    /// <summary>Разброс показаний за секунду (рад/с): в покое это только шум датчика, около 0,0009.</summary>
    private const float TableSpread = 0.0015f, HeadSpread = 0.02f, MovingSpread = 0.08f;
    /// <summary>Насколько соседние секунды покоя могут расходиться: по гироскопу, рад/с, и по направлению тяжести, g.</summary>
    private const float SameGyro = 0.0005f, SameGravity = 0.0007f;
    /// <summary>Столько одинаковых секунд подряд — это стол, а столько — повод признать прежнюю оценку неверной.</summary>
    private const int TableSeconds = 4, DisputeSeconds = 10;
    /// <summary>Смещение больше этого для Beast необычно: чтобы в него поверить, покой нужен долгий.</summary>
    private const float UsualBias = 0.025f;
    /// <summary>Такого смещения (11 градусов в секунду) у исправного датчика не бывает: это ровный поворот, например на стуле.</summary>
    private const float LargestBias = 0.2f;
    /// <summary>Ошибка среднего за секунду покоя и предел точности эталона, рад/с.</summary>
    private const float TableError = 1.5e-4f, BestError = 5e-5f;
    /// <summary>От включения к включению смещение немного меняется само, со временем — тоже (за корень из секунды).</summary>
    private const float RestartError = 2e-4f, Wander = 3e-6f;
    /// <summary>Эталон с большей ожидаемой ошибкой (около 2 градусов в минуту) уже не эталон: очки нагрелись.</summary>
    private const float SureError = 5e-4f;
    /// <summary>Обычная для таких датчиков зависимость от нагрева, рад/с на градус: столько неизвестно, пока её не измерили.</summary>
    private const float UnknownPerDegree = 1e-4f, BestPerDegree = 1.5e-5f;
    /// <summary>Эталоны ближе по температуре про нагрев ничего не скажут; а внутри градуса их можно усреднять.</summary>
    private const float SlopeDegrees = 3, SameDegrees = 1;
    /// <summary>Догадка на голове: точность одной секунды, начальная и наименьшая ошибка, ширина доверия.</summary>
    private const float HeadError = 0.004f, UnknownError = 0.015f, StoredError = 0.002f, HeadScale = 0.003f;

    private readonly record struct Anchor(Vector3 Bias, float Temperature, float Error);

    private Vector3 _first, _sum, _squares, _gravity, _previous, _previousGravity;
    private int _count, _same, _averaged;
    private float _time, _heat, _temperature = float.NaN, _age, _guess = UnknownError;
    private Anchor? _anchor, _base;
    private Vector3 _perDegree, _slopeBefore;
    private float _perDegreeError = UnknownPerDegree, _slopeErrorBefore = UnknownPerDegree;

    /// <summary>Смещение при нынешней температуре.</summary>
    public Vector3 Value { get; private set; }
    /// <summary>Ожидаемая ошибка оценки, рад/с.</summary>
    public float Error { get; private set; } = UnknownError;
    /// <summary>Есть эталон с неподвижных очков, и он ещё годится. Без него экраны заметно уходят вбок.</summary>
    public bool Ready { get; private set; }
    /// <summary>Последний эталон; если его не было — нынешняя догадка.</summary>
    public GyroCalibration Calibration => _anchor is { } a
        ? new(a.Bias, _perDegree, a.Temperature, a.Error, _perDegreeError, true)
        : new(Value, _perDegree, float.IsNaN(_temperature) ? 0 : _temperature, Error, _perDegreeError, false);

    /// <summary>Забывает всё, кроме поправки на нагрев: она — свойство датчика.</summary>
    public void Forget() => Restore(Vector3.Zero);

    /// <summary>Начинает со смещения, о происхождении которого ничего не известно.</summary>
    public void Restore(Vector3 value)
    {
        Value = value;
        Error = _guess = value == Vector3.Zero ? UnknownError : StoredError;
        _anchor = _base = null;
        Ready = false;
        _same = 0;
        ClearWindow();
    }

    public void Restore(in GyroCalibration c)
    {
        Restore(c.Bias);
        if (!c.Measured) return;
        _anchor = _base = new(c.Bias, c.Temperature, MathF.Sqrt(c.Error * c.Error + RestartError * RestartError));
        _perDegree = c.PerDegree;
        _perDegreeError = c.PerDegreeError;
        _age = 0;
        Error = _anchor.Value.Error;
        Ready = true;
    }

    public void ClearWindow() { _count = 0; _time = _heat = 0; _sum = _squares = _gravity = Vector3.Zero; }

    public void Add(Vector3 gyro, Vector3 accel, float temperature, float dt)
    {
        if (_count == 0) _first = gyro;
        // Отклонения считаем от первого отсчёта: так точности float хватает на всё окно.
        var d = gyro - _first;
        _heat += temperature;
        _count++;
        _time += dt;
        if (Largest(Vector3.Abs(d)) > MovingSpread) _same = -1;
        _sum += d;
        _squares += d * d;
        _gravity += accel;
        if (_time < WindowSeconds) return;

        var offset = _sum / _count;
        var mean = _first + offset;
        var gravity = _gravity / _count;
        float spread = _same < 0 ? float.MaxValue : MathF.Sqrt(MathF.Max(0, Largest(_squares / _count - offset * offset)));
        Heat(_heat / _count, _time);
        ClearWindow();
        bool quiet = spread < TableSpread && mean.Length() < LargestBias;
        // Шея тоже бывает почти неподвижна, но не держит несколько секунд одну и ту же скорость и один и тот же наклон.
        bool same = quiet && _same > 0 && (mean - _previous).Length() < SameGyro && (gravity - _previousGravity).Length() < SameGravity;
        _same = same ? _same + 1 : quiet ? 1 : 0;
        (_previous, _previousGravity) = (mean, gravity);

        if (_same >= TableSeconds) Measure(mean);
        else if (!Ready && spread < HeadSpread) Guess(mean);
    }

    /// <summary>Очки лежат: снимает эталон, а по прошлому эталону уточняет поправку на нагрев.</summary>
    private void Measure(Vector3 mean)
    {
        // Ровный медленный поворот выглядит как покой с другим смещением. Верим, только если это надолго.
        bool strange = _anchor is null ? mean.Length() > UsualBias : (mean - Value).Length() > 3 * MathF.Sqrt(Error * Error + TableError * TableError);
        if (strange && _same < DisputeSeconds) return;

        bool fresh = _same == TableSeconds || strange || _averaged == 0 || _anchor is not { } last || MathF.Abs(_temperature - last.Temperature) > SameDegrees;
        if (fresh)
        {
            // Прежний эталон остаётся точкой отсчёта, пока до неё есть заметная разница в нагреве или пока она не устарела.
            if (_anchor is { } old && (_base is not { } b || MathF.Abs(old.Temperature - b.Temperature) >= SlopeDegrees)) _base = old;
            (_slopeBefore, _slopeErrorBefore) = (_perDegree, _perDegreeError);
            _averaged = 0;
            _anchor = new(mean, _temperature, TableError);
        }
        _averaged++;
        var a = _anchor!.Value;
        _anchor = a = new(a.Bias + (mean - a.Bias) / _averaged, a.Temperature + (_temperature - a.Temperature) / _averaged,
            MathF.Max(BestError, TableError / MathF.Sqrt(_averaged)));
        _base ??= a;
        Learn(_base.Value, a);
        _age = 0;
        Heat(_temperature, 0);
    }

    private void Learn(in Anchor from, in Anchor to)
    {
        float degrees = to.Temperature - from.Temperature;
        if (MathF.Abs(degrees) < SlopeDegrees) return;
        float error = MathF.Sqrt(from.Error * from.Error + to.Error * to.Error) / MathF.Abs(degrees);
        float before = _slopeErrorBefore * _slopeErrorBefore, gain = before / (before + error * error);
        _perDegree = Vector3.Lerp(_slopeBefore, (to.Bias - from.Bias) / degrees, gain);
        _perDegreeError = MathF.Max(BestPerDegree, _slopeErrorBefore * MathF.Sqrt(1 - gain));
    }

    /// <summary>Очки на голове, эталона нет. Секунды, далёкие от догадки, — это движение: их вес быстро падает.</summary>
    private void Guess(Vector3 mean)
    {
        var innovation = mean - Value;
        float off = innovation.Length() / (HeadScale + 2 * _guess), trust = 1 / ((1 + off * off) * (1 + off * off));
        float p = _guess * _guess, gain = trust * p / (p + HeadError * HeadError);
        Value += innovation * gain;
        // Держаться не за что: пусть догадка остаётся подвижной и хотя бы не копит ошибку.
        Error = _guess = MathF.Max(HeadError, MathF.Sqrt(p * (1 - gain)));
    }

    /// <summary>Пересчитывает эталон на новую температуру и решает, можно ли ему ещё верить.</summary>
    private void Heat(float temperature, float seconds)
    {
        // Датчик температуры шагает по 0,2 градуса: сглаживаем, чтобы шаг не дёргал картинку.
        _temperature = float.IsNaN(_temperature) ? temperature : _temperature + (temperature - _temperature) * (1 - MathF.Exp(-seconds / 10));
        _age += seconds;
        if (_anchor is not { } a) return;
        float heated = _temperature - a.Temperature, slope = heated * _perDegreeError;
        float error = MathF.Sqrt(a.Error * a.Error + slope * slope + Wander * Wander * _age);
        bool sure = error <= SureError;
        if (Ready && !sure) _guess = StoredError;
        Ready = sure;
        if (!sure) return;
        Value = a.Bias + _perDegree * heated;
        Error = error;
    }

    private static float Largest(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));
}
