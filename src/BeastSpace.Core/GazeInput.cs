namespace BeastSpace.Core;

/// <summary>Кнопки Beast. Очки сообщают не нажатие, а новое значение настройки, которую кнопка меняет.</summary>
public enum GlassesButton
{
    /// <summary>L+ и L−: яркость или громкость.</summary>
    LeftPlus, LeftMinus,
    /// <summary>R+ и R−: затемнение линз.</summary>
    RightPlus, RightMinus,
    /// <summary>R1 коротко: встроенный 3DoF.</summary>
    Mode,
    /// <summary>R1 долго: центрирование.</summary>
    Recenter,
}

public readonly record struct ButtonPress(GlassesButton Button, ushort RestoreId, byte[] RestorePayload);

/// <summary>
/// Превращает сообщения очков в нажатия. Помнит исходное значение каждой настройки, чтобы вернуть его после нажатия:
/// тогда клик не меняет яркость, а кнопка не упирается в край шкалы, где очки перестают сообщать о нажатиях.
/// </summary>
public sealed class ButtonDecoder
{
    private readonly Dictionary<ushort, int> _rest = [];

    private static (ushort Set, int Max) Setting(ushort report) => report switch
    {
        VitureProtocol.ReportBrightness => (VitureProtocol.SetBrightness, VitureProtocol.MaxBrightness),
        VitureProtocol.ReportVolume => (VitureProtocol.SetVolume, VitureProtocol.MaxVolume),
        VitureProtocol.ReportFilm => (VitureProtocol.SetFilm, VitureProtocol.MaxFilm),
        VitureProtocol.ReportDof => (VitureProtocol.SetDof, 0),
        _ => (0, 0),
    };

    public void Clear() => _rest.Clear();
    /// <summary>Значение покоя; −1 — ещё неизвестно.</summary>
    public int Rest(ushort report) => _rest.GetValueOrDefault(report, -1);

    /// <summary>Задаёт значение покоя. Возвращает команду, если с края шкалы нужно отступить на шаг.</summary>
    public (ushort Id, byte[] Payload)? SetRest(ushort report, int value)
    {
        var (set, max) = Setting(report);
        if (set == 0 || value < 0) return null;
        int rest = max == 0 ? 0 : Math.Clamp(value, 1, max - 1);
        _rest[report] = rest;
        return rest == value ? null : (set, Payload(set, rest));
    }

    public ButtonPress? Decode(ushort report, int value)
    {
        if (report == VitureProtocol.ReportRecenter) return new(GlassesButton.Recenter, 0, []);
        var (set, _) = Setting(report);
        if (set == 0) return null;
        if (!_rest.TryGetValue(report, out int rest)) { SetRest(report, value); return null; }
        // Это эхо нашей же команды возврата.
        if (value == rest) return null;
        var button = report switch
        {
            VitureProtocol.ReportDof => GlassesButton.Mode,
            VitureProtocol.ReportFilm => value > rest ? GlassesButton.RightPlus : GlassesButton.RightMinus,
            _ => value > rest ? GlassesButton.LeftPlus : GlassesButton.LeftMinus,
        };
        return new(button, set, Payload(set, rest));
    }

    /// <summary>Яркость и громкость очки ждут двумя байтами, остальное — одним.</summary>
    public static byte[] Payload(ushort set, int value) => set is VitureProtocol.SetBrightness or VitureProtocol.SetVolume ? [(byte)value, 0] : [(byte)value];
}

/// <summary>
/// Курсор, который ведёт голова: в покое не дрожит, при быстром повороте не отстаёт.
/// Помнит недавний путь, потому что нажатие кнопки на очках само качает голову.
/// </summary>
public sealed class GazeCursor
{
    private readonly Queue<(double T, double X, double Y)> _path = new();
    private double _x, _y, _speed, _t, _heldUntil;
    private bool _has;

    public void Reset() { _has = false; _path.Clear(); _heldUntil = 0; }

    /// <param name="smoothing">0 — без сглаживания, 1 — самое сильное.</param>
    public (double X, double Y) Update(double x, double y, double t, double smoothing)
    {
        double dt = Math.Clamp(t - _t, 0.0005, 0.1);
        _t = t;
        // Переход на другой экран — это скачок координат, а не движение.
        if (!_has || Math.Abs(x - _x) + Math.Abs(y - _y) > 700) { (_x, _y, _speed, _has) = (x, y, 0, true); _path.Clear(); }
        else if (t < _heldUntil) return (_x, _y);
        else
        {
            double speed = Math.Sqrt((x - _x) * (x - _x) + (y - _y) * (y - _y)) / dt;
            _speed += (Math.Min(speed, 20000) - _speed) * (1 - Math.Exp(-2 * Math.PI * 4 * dt));
            // Дрожание головы само выглядит как скорость в пару сотен пикселей в секунду.
            double cutoff = 0.7 + (1 - Math.Clamp(smoothing, 0, 1)) * 5 + Math.Max(0, _speed - 250) * 0.003;
            double k = 1 - Math.Exp(-2 * Math.PI * cutoff * dt);
            _x += (x - _x) * k;
            _y += (y - _y) * k;
        }
        _path.Enqueue((t, _x, _y));
        while (_path.Count > 1 && _path.Peek().T < t - 0.4) _path.Dequeue();
        return (_x, _y);
    }

    /// <summary>Возвращает курсор туда, где он был до толчка от нажатия, и держит его там.</summary>
    public (double X, double Y) Press(double now, double back = 0.15, double hold = 0.25)
    {
        foreach (var p in _path) if (p.T <= now - back) (_x, _y) = (p.X, p.Y);
        _heldUntil = now + hold;
        return (_x, _y);
    }
}

/// <summary>Что сейчас делает взгляд.</summary>
public enum GazeMode { Off, Cursor, Move }
/// <summary>Что меняет движение головы, пока экран взят.</summary>
public enum GrabAction { Move, Tilt, Distance }

/// <summary>Экран, взятый взглядом: движение головы переносит его, наклоняет или отодвигает.</summary>
public sealed class ScreenGrab(ScreenConfig screen, double yaw, double pitch)
{
    private readonly ScreenConfig _start = screen.Clone(), _origin = screen.Clone();
    private double _yaw = yaw, _pitch = pitch;
    public ScreenConfig Screen { get; } = screen;
    public GrabAction Action { get; private set; }

    /// <summary>Возвращает экран туда, где его взяли.</summary>
    public void Cancel() =>
        (Screen.Yaw, Screen.Pitch, Screen.TiltX, Screen.TiltY, Screen.Distance, Screen.DiagonalInches) = (_origin.Yaw, _origin.Pitch, _origin.TiltX, _origin.TiltY, _origin.Distance, _origin.DiagonalInches);

    public void Next(double yaw, double pitch)
    {
        Action = (GrabAction)(((int)Action + 1) % 3);
        (_yaw, _pitch) = (yaw, pitch);
        (_start.Yaw, _start.Pitch, _start.TiltX, _start.TiltY, _start.Distance, _start.DiagonalInches) = (Screen.Yaw, Screen.Pitch, Screen.TiltX, Screen.TiltY, Screen.Distance, Screen.DiagonalInches);
    }

    public void Update(double yaw, double pitch, SpaceSurface surface)
    {
        double dy = Math.IEEERemainder(yaw - _yaw, 360), dp = pitch - _pitch, max = SpaceLayout.MaxPitch(surface);
        switch (Action)
        {
            case GrabAction.Move:
                Screen.Yaw = Math.Round(Math.IEEERemainder(_start.Yaw + dy, 360), 2);
                Screen.Pitch = Math.Round(Math.Clamp(_start.Pitch + dp, -max, max), 2);
                break;
            case GrabAction.Tilt:
                Screen.TiltY = Math.Round(Math.Clamp(_start.TiltY + dy * 2, -80, 80), 1);
                Screen.TiltX = Math.Round(Math.Clamp(_start.TiltX + dp * 2, -80, 80), 1);
                break;
            case GrabAction.Distance:
                // Диагональ та же: дальше — мельче, ближе — крупнее, как у настоящего монитора.
                Screen.Distance = Math.Round(Math.Clamp(_start.Distance * Math.Exp(dp / 20), 0.3, 20), 2);
                break;
        }
    }
}
