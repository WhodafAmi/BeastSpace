namespace BeastSpace.Platform;

using BeastSpace.Core;

/// <summary>
/// Встроенное слежение очков выключается, только пока картинку держит программа. В остальное время очками распоряжается человек:
/// кнопки и режим закрепления в них работают как обычно.
/// </summary>
public sealed class DofKeeper
{
    private int _own = -1;
    private bool _holding;

    /// <param name="busy">В очках сейчас картинка программы.</param>
    /// <param name="look">Пора запомнить, какой режим человек выбрал сам.</param>
    public async Task TickAsync(GlassesLink g, bool busy, bool look)
    {
        if (busy)
        {
            if (_holding) return;
            _holding = true;
            await g.SetAsync(VitureProtocol.SetDof, 0);
        }
        else if (_holding)
        {
            _holding = false;
            if (_own > 0) await g.SetAsync(VitureProtocol.SetDof, (byte)_own);
        }
        else if (look && await g.GetAsync(VitureProtocol.GetDof) is >= 0 and var now) _own = now;
    }
}

/// <summary>
/// Android иногда отвечает на ожидание отчёта USB пустотой вместо «время вышло»: пауза в данных выглядела как отключение очков.
/// Настоящая ошибка возвращается сразу и повторяется подряд.
/// </summary>
public struct UsbSilence
{
    public const int Limit = 50;
    private int _failures;

    /// <summary>Пришли данные.</summary>
    public void Heard() => _failures = 0;

    /// <returns>true — очков больше нет.</returns>
    public bool Failed(TimeSpan waited)
    {
        if (waited >= TimeSpan.FromMilliseconds(100)) { _failures = 0; return false; }
        return ++_failures >= Limit;
    }
}
