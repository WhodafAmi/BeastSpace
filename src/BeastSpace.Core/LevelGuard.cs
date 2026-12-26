using System.Diagnostics;
using BeastSpace.Platform;

namespace BeastSpace.Core;

/// <summary>
/// Отдаёт кнопки очков программе, не давая им менять настройки. Отключить кнопки Beast не умеет: прошивка сначала меняет яркость,
/// громкость или затемнение, потом сообщает об этом. Поэтому прежнее значение уходит обратно сразу, не дожидаясь ответа на прошлую
/// команду, а когда нажатия стихли, проверяется, что настройки действительно вернулись.
/// </summary>
public sealed class LevelGuard
{
    private static readonly (ushort Get, ushort Set, ushort Report)[] Levels =
    [
        (VitureProtocol.GetBrightness, VitureProtocol.SetBrightness, VitureProtocol.ReportBrightness),
        (VitureProtocol.GetVolume, VitureProtocol.SetVolume, VitureProtocol.ReportVolume),
        (VitureProtocol.GetFilm, VitureProtocol.SetFilm, VitureProtocol.ReportFilm),
    ];
    /// <summary>Одно нажатие громкости может прийти дважды: от очков и от Windows.</summary>
    private const double Twin = 0.25;

    private readonly Lock _gate = new();
    private readonly ButtonDecoder _buttons = new();
    /// <summary>Что выбрал сам человек: к этому всё и возвращается.</summary>
    private readonly Dictionary<ushort, int> _chosen = [];
    private readonly double[] _volumeAt = [double.NegativeInfinity, double.NegativeInfinity];
    private bool _held;
    private int _change;
    private double _releasedAt = double.NegativeInfinity;

    /// <summary>Через сколько миллисекунд после последнего нажатия сверять настройки.</summary>
    public int SettleMs { get; init; } = 300;

    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>Начался вывод: запоминает настройки заранее, чтобы и первое нажатие в режиме было распознано и отменено.</summary>
    public Task StartAsync(GlassesLink? g)
    {
        lock (_gate)
        {
            _buttons.Clear();
            _buttons.SetRest(VitureProtocol.ReportDof, 0);
            _chosen.Clear();
            _held = false;
            _change++;
        }
        return g is null ? Task.CompletedTask : LearnAsync(g);
    }

    private async Task LearnAsync(GlassesLink g)
    {
        foreach (var (get, _, report) in Levels)
        {
            lock (_gate) if (_chosen.ContainsKey(report)) continue;
            int value = await g.GetAsync(get);
            (ushort Id, byte[] Payload)? step = null;
            lock (_gate)
            {
                // Пока ждали ответ, значение могло прийти само: оно новее.
                if (value < 0 || !_chosen.TryAdd(report, value)) continue;
                if (_held) step = _buttons.SetRest(report, value);
            }
            if (step is { } s) await g.PostAsync(s.Id, s.Payload);
        }
    }

    /// <summary>Кнопки теперь наши. Настройки отходят от краёв шкалы: на краю очки о нажатиях не сообщают.</summary>
    public async Task HoldAsync(GlassesLink g)
    {
        var steps = new List<(ushort Id, byte[] Payload)>();
        lock (_gate)
        {
            if (_held) return;
            _held = true;
            _change++;
            foreach (var (report, value) in _chosen) if (_buttons.SetRest(report, value) is { } s) steps.Add(s);
        }
        var system = g.HoldButtonsAsync(true);
        foreach (var (id, payload) in steps) await g.PostAsync(id, payload);
        await system;
        await LearnAsync(g);
        await SettleAsync(g);
    }

    /// <summary>Кнопки снова обычные, настройки — какими их выбрал человек.</summary>
    public async Task ReleaseAsync(GlassesLink g)
    {
        var back = new List<(ushort Id, byte[] Payload)>();
        lock (_gate)
        {
            if (!_held) return;
            _held = false;
            _releasedAt = Now;
            _change++;
            foreach (var (_, set, report) in Levels)
                if (_chosen.TryGetValue(report, out int value) && _buttons.Rest(report) != value) back.Add((set, ButtonDecoder.Payload(set, value)));
        }
        var system = g.HoldButtonsAsync(false);
        foreach (var (id, payload) in back) await g.PostAsync(id, payload);
        await system;
        await SettleAsync(g);
    }

    /// <summary>Настройку поменяли из программы: ползунком или горячей клавишей. Это выбор человека, отменять его нельзя.</summary>
    public void OnSent(GlassesLink g, ushort set, int value)
    {
        if (Levels.FirstOrDefault(l => l.Set == set) is not { Report: not 0 } level) return;
        (ushort Id, byte[] Payload)? step;
        lock (_gate)
        {
            _chosen[level.Report] = value;
            _change++;
            step = _held ? _buttons.SetRest(level.Report, value) : null;
        }
        if (step is { } s) _ = g.PostAsync(s.Id, s.Payload);
    }

    /// <summary>Сообщение очков, из любого потока. Возвращает нажатие, если оно предназначено программе.</summary>
    public ButtonPress? OnReport(GlassesLink? g, ushort id, int value)
    {
        ButtonPress p;
        lock (_gate)
        {
            if (id == VitureProtocol.SystemVolume)
            {
                if (!_held || IsTwin(1)) return null;
                p = new(value > 0 ? GlassesButton.LeftPlus : GlassesButton.LeftMinus, 0, []);
            }
            else
            {
                bool level = Levels.Any(l => l.Report == id);
                // Запоздалое эхо последнего возврата, а не выбор человека.
                if (level && !_held && Now - _releasedAt < 0.6 && value == _buttons.Rest(id)) return null;
                if (level && (!_held || !_chosen.ContainsKey(id)))
                {
                    _chosen[id] = value;
                    _change++;
                    if (!_held) return null;
                }
                if (_buttons.Decode(id, value) is not { } found) return null;
                p = found;
            }
        }
        if (g is not null && id != VitureProtocol.ReportRecenter)
        {
            if (p.RestoreId != 0) _ = g.PostAsync(p.RestoreId, p.RestorePayload);
            _ = SettleAsync(g);
        }
        // Настройка возвращается в любом случае, а щелчок нужен один.
        lock (_gate) if (id == VitureProtocol.ReportVolume && IsTwin(0)) return null;
        return p;
    }

    private bool IsTwin(int source)
    {
        double now = Now;
        if (now - _volumeAt[1 - source] < Twin) { _volumeAt[1 - source] = double.NegativeInfinity; return true; }
        _volumeAt[source] = now;
        return false;
    }

    private async Task SettleAsync(GlassesLink g)
    {
        int change;
        lock (_gate) change = ++_change;
        bool Stale() { lock (_gate) return change != _change; }
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(SettleMs);
            if (Stale()) return;
            bool good = true;
            foreach (var (get, set, report) in Levels.Append((VitureProtocol.GetDof, VitureProtocol.SetDof, VitureProtocol.ReportDof)))
            {
                int wanted;
                lock (_gate) wanted = report == VitureProtocol.ReportDof ? 0 : !_chosen.TryGetValue(report, out int c) ? -1 : _held ? _buttons.Rest(report) : c;
                if (wanted < 0) continue;
                int now = await g.GetAsync(get);
                // Пока спрашивали, нажали ещё раз: сверит уже то нажатие.
                if (Stale()) return;
                if (now < 0 || now == wanted) continue;
                good = false;
                Log.Info($"Кнопки очков: настройка 0x{set:X4} осталась {now}, возвращаю {wanted}.");
                await g.PostAsync(set, ButtonDecoder.Payload(set, wanted));
            }
            if (good) return;
        }
    }
}
