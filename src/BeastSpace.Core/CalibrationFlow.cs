using System.Diagnostics;
using System.Numerics;
using BeastSpace.Platform;

namespace BeastSpace.Core;

/// <summary>Чем мастер общается с человеком: на компьютере это окно и очки, на телефоне — его экран.</summary>
public interface ICalibrationStage
{
    /// <summary>Что делать сейчас. Title виден и в очках.</summary>
    void Say(string title, string text);
    void Progress(string text);
    void Show(PatternKind pattern);
    /// <summary>Человек подтвердил: пробел, кнопка в окне или R1 на очках.</summary>
    Task PressAsync(CancellationToken cancel);
}

/// <summary>Шаги калибровки. Каждый измеряет, перепроверяет себя и только потом что-то меняет.</summary>
public sealed class CalibrationFlow(GlassesLink glasses, ICalibrationStage stage)
{
    /// <summary>Сколько длится проверка увода на столе.</summary>
    public double CheckSeconds { get; init; } = 30;
    /// <summary>Сколько ждать неподвижности.</summary>
    public double Patience { get; init; } = 60;
    private const float Moved = 0.03f;
    private const string OldHost = "Измерено верно, но компьютер с очками не знает таких поправок: обновите на нём BeastSpace и повторите.";

    /// <summary>Гироскоп на столе: снимает смещение и полминуты смотрит, уходит ли курс.</summary>
    public async Task<Measured> GyroAsync(CancellationToken cancel)
    {
        stage.Show(PatternKind.Blank);
        stage.Say("Гироскоп", "Положите очки на стол, дужками вниз или на бок — как угодно, лишь бы не качались. Лучше, если они уже поработали минут пять и прогрелись. Затем подтвердите и не трогайте их и стол около минуты.");
        await stage.PressAsync(cancel);
        await Task.Delay(800, cancel);
        glasses.Recalibrate();
        var clock = Stopwatch.StartNew();
        // Через мост ответ приходит не сразу: сначала дожидаемся, что прежняя калибровка забыта.
        while (glasses.BiasReady && clock.Elapsed.TotalSeconds < 2) await Task.Delay(50, cancel);
        while (!glasses.BiasReady)
        {
            stage.Progress($"Жду полной неподвижности… {clock.Elapsed.TotalSeconds:F0} с");
            if (clock.Elapsed.TotalSeconds > Patience) return new(0, false, "Очки не лежат неподвижно: стол дрожит или их задевают. Положите их на пол или другую твёрдую поверхность и повторите.");
            await Task.Delay(100, cancel);
        }
        // Чем дольше покой, тем точнее эталон: даём ему набраться, потом меряем, что вышло.
        for (double t = Math.Min(8, CheckSeconds / 3); t > 0; t--) { stage.Progress($"Уточняю… {t:F0}"); await Task.Delay(TimeSpan.FromSeconds(Math.Min(1, t)), cancel); }
        var from = glasses.Pose.Orientation;
        clock.Restart();
        while (clock.Elapsed.TotalSeconds < CheckSeconds)
        {
            var pose = glasses.Pose;
            if (!pose.Valid) return new(0, false, "Связь с очками прервалась. Повторите.");
            if (pose.AngularVelocity.Length() > Moved) return new(0, false, "Очки шевельнули во время проверки. Повторите.");
            stage.Progress($"Проверяю увод: {Math.Abs(CalibrationMath.Twist(from, pose.Orientation)) * 180 / Math.PI:F2}° · осталось {CheckSeconds - clock.Elapsed.TotalSeconds:F0} с");
            await Task.Delay(100, cancel);
        }
        var result = CalibrationMath.Drift(CalibrationMath.Twist(from, glasses.Pose.Orientation), CheckSeconds);
        return result with { Text = "Увод на столе " + result.Text };
    }

    /// <summary>Масштаб поворота: полный оборот на стуле туда и обратно к одной и той же отметке.</summary>
    public async Task<Measured> TurnAsync(CancellationToken cancel)
    {
        if (!glasses.BiasReady) return new(0, false, "Сначала пройдите шаг «Гироскоп»: без него за оборот накопится лишний увод.");
        if (glasses.Adjustment is not { } now) return new(0, false, OldHost);
        stage.Show(PatternKind.Center);
        stage.Say("Полный оборот", "Сядьте на вращающийся стул, выберите впереди тонкую вертикальную отметку — косяк, край шкафа, чем дальше, тем лучше. Голову держите прямо, поворачивайтесь всем телом. Совместите линию в очках с отметкой, замрите и подтвердите.");
        await stage.PressAsync(cancel);
        var start = await SteadyAsync(cancel);
        var turns = new double[2];
        for (int i = 0; i < 2; i++)
        {
            var meter = new TurnMeter();
            meter.Add(start);
            stage.Say(i == 0 ? "Оборот в любую сторону" : "Теперь обратно", (i == 0 ? "Повернитесь на полный круг в любую сторону" : "Повернитесь на полный круг в обратную сторону") + ", снова совместите линию с той же отметкой, замрите и подтвердите. Быстро крутиться не нужно.");
            var press = stage.PressAsync(cancel);
            while (!press.IsCompleted)
            {
                if (glasses.Pose is { Valid: true } pose) meter.Add(pose.Orientation);
                stage.Progress($"Повернулись на {Math.Abs(meter.Angle) * 180 / Math.PI:F0}°");
                await Task.WhenAny(press, Task.Delay(20, cancel));
            }
            await press;
            start = await SteadyAsync(cancel, meter);
            meter.Add(start);
            turns[i] = meter.Angle;
            if (CalibrationMath.YawScale(turns[i], now.YawScale) is { Good: false } bad) return bad;
        }
        var result = CalibrationMath.YawScale(turns[0], turns[1], now.YawScale);
        return result.Good && !await glasses.AdjustAsync(now with { YawScale = (float)result.Value }) ? new(0, false, OldHost) : result;
    }

    /// <summary>Поле зрения: предмет по очереди совмещают с двумя линиями, а угол между ними меряет гироскоп.</summary>
    /// <param name="distance">До предмета, м.</param>
    public async Task<Measured> ViewAsync(double distance, CancellationToken cancel)
    {
        var values = new List<double>();
        string trouble = "";
        var result = CalibrationMath.FovResult(values);
        while (!result.Good && values.Count < 6)
        {
            stage.Show(PatternKind.LeftLine);
            stage.Say($"Поле зрения · {values.Count + 1}", $"{trouble}Закройте один глаз. Поворачивая только голову, наведите яркую левую линию на край предмета, замрите и подтвердите.");
            await stage.PressAsync(cancel);
            var left = await SteadyAsync(cancel);
            stage.Show(PatternKind.RightLine);
            stage.Say($"Поле зрения · {values.Count + 1}", "Глаз не меняйте. Теперь наведите яркую правую линию на тот же край, замрите и подтвердите.");
            await stage.PressAsync(cancel);
            var right = await SteadyAsync(cancel);
            // Чтобы предмет оказался слева, голову поворачивают вправо, потом влево: курс обязан вырасти.
            double turn = Math.IEEERemainder(ViewController.YawPitch(right).Yaw - ViewController.YawPitch(left).Yaw, 2 * Math.PI);
            if (turn < 0.15) { trouble = "Голова почти не повернулась или повернулась не туда: сначала левая линия, потом правая. Ещё раз. "; continue; }
            trouble = "";
            values.Add(CalibrationMath.FovDiagonal(turn, CalibrationPattern.Line, distance));
            // Один промах не должен портить всё: из четырёх и больше отбрасываем самый далёкий от середины.
            var kept = values.ToList();
            if (kept.Count > 3) { double middle = CalibrationMath.FovResult(values).Value; kept.Remove(kept.MaxBy(v => Math.Abs(v - middle))); }
            result = CalibrationMath.FovResult(kept);
            stage.Progress(result.Text);
        }
        return result;
    }

    /// <summary>Наклон датчика: линию в очках держат вровень с настоящей горизонталью.</summary>
    public async Task<Measured> LevelAsync(CancellationToken cancel)
    {
        if (glasses.Adjustment is not { } now) return new(0, false, OldHost);
        stage.Show(PatternKind.Level);
        var seen = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            stage.Say($"Горизонт · {i + 1} из 3", i == 0
                ? "Встаньте прямо напротив горизонтального края на высоте глаз: верх шкафа, полка, рама телевизора. Наклоняя голову вбок, поставьте линию точно вдоль края, замрите и подтвердите."
                : "Покачайте головой, снова поставьте линию вдоль того же края, замрите и подтвердите.");
            await stage.PressAsync(cancel);
            seen.Add(CalibrationMath.RollOf(await SteadyAsync(cancel)));
            stage.Progress($"Наклон {seen[^1]:F1}°");
        }
        var result = CalibrationMath.RollResult(seen, now.RollDeg);
        return result.Good && !await glasses.AdjustAsync(now with { RollDeg = (float)result.Value }) ? new(0, false, OldHost) : result;
    }

    private async Task<Quaternion> SteadyAsync(CancellationToken cancel, TurnMeter? meter = null)
    {
        var steady = new SteadyPose();
        long last = Stopwatch.GetTimestamp();
        stage.Progress("Замрите…");
        while (true)
        {
            await Task.Delay(8, cancel);
            var pose = glasses.Pose;
            double dt = Stopwatch.GetElapsedTime(last).TotalSeconds;
            last = Stopwatch.GetTimestamp();
            if (!pose.Valid) continue;
            meter?.Add(pose.Orientation);
            if (steady.Add(pose.Orientation, pose.AngularVelocity.Length(), dt) is { } found) { stage.Progress("Есть"); return found; }
        }
    }
}
