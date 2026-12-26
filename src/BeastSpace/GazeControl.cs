using System.Diagnostics;
using System.Runtime.InteropServices;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;

namespace BeastSpace;

/// <summary>
/// Мышь и расстановка экранов без рук на столе: направление задаёт голова, нажатия — кнопки очков или горячие клавиши.
/// Режим курсора: L+ — левая кнопка, L− — правая, R+ — зажать и отпустить, R− — палец на экране (прокрутка).
/// Режим экранов: L+ — взять и поставить, L− — что меняет голова, R+ и R− — размер. Режимы переключаются горячими клавишами.
/// </summary>
public sealed class GazeControl(Session session)
{
    private readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly Lock _gate = new();
    private readonly LevelGuard _levels = new();
    private readonly GazeCursor _cursor = new();
    private GazePoint? _gaze;
    private (int X, int Y)? _placed, _manual;
    private bool _held, _touching, _touchReady;
    private ScreenGrab? _grab;

    /// <summary>Идёт калибровка: кнопка R1 подтверждает шаг, остальные кнопки ничего не делают.</summary>
    public Action? Confirm { get; set { field = value; if (value is not null) SetMode(GazeMode.Off, quiet: true); } }

    public GazeMode Mode { get; private set; }
    /// <summary>
    /// Сколько секунд без нажатий экран может ходить за головой и сколько длится сам режим расстановки. Кнопки в нём те же, что меняют
    /// яркость, поэтому экран легко взять нечаянно: дальше он оставался бы перед глазами при любом виде слежения.
    /// </summary>
    internal double HoldSeconds { get; set; } = 20;
    internal double IdleSeconds { get; set; } = 60;
    private double _usedAt, _toldAt;
    /// <summary>Экран взят: положение надо обновлять часто.</summary>
    public bool Grabbing => _grab is not null;
    /// <summary>Подсказка для показа в очках. Вызывается из потока интерфейса.</summary>
    public event Action<string>? Hint;
    public event Action? FollowRequested;
    private long _lastR1 = -1000;
    /// <summary>Экран поставлен на новое место.</summary>
    public event Action<ScreenConfig>? Placed;

    private GazeConfig Config => session.Config.Gaze;
    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    // ───────────── Кнопки очков ─────────────

    /// <summary>Вызывается при запуске вывода: встроенный 3DoF выключен, его кнопка теперь наша.</summary>
    public void Start() => _ = _levels.StartAsync(session.Glasses);

    /// <summary>Яркость, громкость или затемнение поменяли из программы.</summary>
    public void OnSent(GlassesLink g, ushort id, int value)
    {
        if (Config.Buttons) _levels.OnSent(g, id, value);
    }

    /// <summary>Отпускает всё зажатое и возвращает очкам прежние настройки.</summary>
    public void Stop() { Release(); SetMode(GazeMode.Off, quiet: true); _ui.Post(_ => Drop(), null); }

    /// <summary>Ставит взятый экран на место: дальше сменится точка отсчёта, и он прыгнул бы. Из потока интерфейса.</summary>
    public void LetGo() => Drop();

    /// <summary>Сообщение очков, из любого потока.</summary>
    public void OnReport(ushort id, int value)
    {
        if (!session.Active || session.Engine is null) return;
        // Долгое R1 — отдельная команда очков, независимая от эмуляции мыши.
        if (id == VitureProtocol.ReportRecenter)
        {
            if (Confirm is null) _ui.Post(_ =>
            {
                if (Confirm is not null || !session.Active || session.Engine is null) return;
                Log.Info("Кнопка очков: Recenter.");
                session.Recenter();
            }, null);
            return;
        }
        if (Confirm is null && (!Config.Buttons || id == VitureProtocol.ReportDof))
        {
            // Кнопки не наши, но встроенное слежение поверх нашего двигало бы экраны дважды.
            if (id == VitureProtocol.ReportDof && value != 0)
            {
                _ = session.Glasses?.PostAsync(VitureProtocol.SetDof, [0]);
                // Ноль — эхо сброса 3DoF. Объединяем повторные сообщения одного нажатия.
                if (value is not (1 or 2)) return;
                var now = Environment.TickCount64;
                var last = Interlocked.Read(ref _lastR1);
                if (now - last < 350 || Interlocked.CompareExchange(ref _lastR1, now, last) != last) return;
                var engine = session.Engine;
                _ui.Post(_ =>
                {
                    if (Confirm is null && session.Active && session.Engine == engine) FollowRequested?.Invoke();
                }, null);
            }
            return;
        }
        if (_levels.OnReport(session.Glasses, id, value) is not { } p) return;
        // Режим выключили, пока нажатие шло сюда.
        if (Mode == GazeMode.Off && p.Button != GlassesButton.Mode) return;
        if (Confirm is { } confirm) { if (p.Button == GlassesButton.Mode) confirm(); return; }
        Log.Info($"Кнопка очков: {p.Button}, режим {Mode}.");
        _usedAt = Now;
        switch (p.Button)
        {
            case GlassesButton.Mode: return;

            case GlassesButton.LeftPlus when Mode == GazeMode.Cursor: Click(Config.SwapClicks); break;
            case GlassesButton.LeftMinus when Mode == GazeMode.Cursor: Click(!Config.SwapClicks); break;
            case GlassesButton.RightPlus when Mode == GazeMode.Cursor: ToggleHold(); break;
            case GlassesButton.RightMinus when Mode == GazeMode.Cursor: ToggleTouch(); break;
            case GlassesButton.LeftPlus: ToggleGrab(); break;
            case GlassesButton.LeftMinus: NextAction(); break;
            case GlassesButton.RightPlus: Resize(1.06); break;
            case GlassesButton.RightMinus: Resize(1 / 1.06); break;
        }
    }

    public string Key(HotkeyAction action) => session.Config.Hotkeys.FirstOrDefault(h => h.Action == action)?.Keys ?? "—";

    public void Toggle(GazeMode mode)
    {
        if (Confirm is null) SetMode(Mode == mode ? GazeMode.Off : mode);
    }

    private void SetMode(GazeMode mode, bool quiet = false)
    {
        if (mode == Mode) return;
        bool wasOff = Mode == GazeMode.Off;
        Release();
        _ui.Post(_ => Drop(), null);
        Mode = mode;
        _usedAt = Now;
        lock (_gate) { _cursor.Reset(); (_placed, _manual) = (null, null); }
        if (session.Engine is { } e) e.Highlight = mode == GazeMode.Move ? ScreenHighlight.Gaze : ScreenHighlight.None;
        if (session.Glasses is { } g)
        {
            if (wasOff && Config.Buttons) _ = _levels.HoldAsync(g);
            if (mode == GazeMode.Off) _ = _levels.ReleaseAsync(g);
        }
        if (quiet) return;
        Log.Info($"Режим взгляда: {mode}.");
        Say(mode switch
        {
            GazeMode.Cursor when !Config.Buttons => $"Курсор взглядом · {Key(HotkeyAction.GazeCursor)} выйти\n{Key(HotkeyAction.GazeLeft)} левый · {Key(HotkeyAction.GazeRight)} правый",
            GazeMode.Move when !Config.Buttons => $"Расстановка · {Key(HotkeyAction.GazeMove)} выйти\n{Key(HotkeyAction.GazeLeft)} взять / поставить · {Key(HotkeyAction.GazeRight)} действие",
            GazeMode.Cursor => $"Курсор ведёт взгляд\nL+ {(Config.SwapClicks ? "правая" : "левая")} · L− {(Config.SwapClicks ? "левая" : "правая")} · R+ зажать · R− палец",
            GazeMode.Move => "Расстановка экранов\nL+ взять / поставить · L− наклон, расстояние · R± размер",
            _ => "Обычный режим",
        });
    }

    // ───────────── Курсор ─────────────

    /// <summary>Каждый кадр из потока рендера.</summary>
    public void OnGaze(GazePoint gaze)
    {
        lock (_gate)
        {
            _gaze = gaze;
            if (Mode != GazeMode.Cursor || gaze.Area is not { } d) return;
            var (x, y) = _cursor.Update(d.X + gaze.Uv.X * (d.Width - 1), d.Y + gaze.Uv.Y * (d.Height - 1), Now, Config.Smoothing / 100);
            var at = ((int)Math.Round(x), (int)Math.Round(y));
            if (_touching) { Touch(at, TouchUpdate); return; }
            if (GetCursorPos(out var real))
            {
                // Пользователь взялся за мышь: уступаем, пока он снова не поведёт головой.
                if (_placed is { } p && Math.Abs(real.X - p.X) + Math.Abs(real.Y - p.Y) > 4) { _manual = at; _placed = null; }
                if (_manual is { } m) { if (Math.Abs(at.Item1 - m.X) + Math.Abs(at.Item2 - m.Y) < 160) return; _manual = null; }
                if ((real.X, real.Y) == at) { _placed = at; return; }
            }
            SetCursorPos(at.Item1, at.Item2);
            // Windows не пускает курсор за край рабочего стола, поэтому запоминаем фактическое место.
            _placed = GetCursorPos(out var set) ? (set.X, set.Y) : at;
        }
    }

    /// <summary>Нажатие качает голову, поэтому щёлкаем там, куда взгляд был направлен чуть раньше.</summary>
    private (int X, int Y) Steady()
    {
        var (x, y) = _cursor.Press(Now);
        var at = ((int)Math.Round(x), (int)Math.Round(y));
        if (_manual is null && _placed is not null) { SetCursorPos(at.Item1, at.Item2); _placed = GetCursorPos(out var set) ? (set.X, set.Y) : at; }
        return at;
    }

    public void Click(bool right)
    {
        lock (_gate)
        {
            if (Mode == GazeMode.Cursor) Steady();
            else if (!session.CursorToGaze()) return;
            if (_held) { _held = false; Mouse(LeftUp); if (!right) return; }
            Mouse(right ? RightDown : LeftDown, right ? RightUp : LeftUp);
        }
    }

    public void ToggleHold()
    {
        lock (_gate)
        {
            if (!_held && Mode == GazeMode.Off && !session.CursorToGaze()) return;
            if (!_held && Mode == GazeMode.Cursor) Steady();
            _held = !_held;
            Mouse(_held ? LeftDown : LeftUp);
        }
        Say(_held ? "Левая кнопка зажата" : "Отпущено");
    }

    /// <summary>Палец на экране под взглядом: страница прокручивается вслед за головой.</summary>
    public void ToggleTouch()
    {
        lock (_gate)
        {
            if (Mode != GazeMode.Cursor || _gaze?.Area is null) return;
            if (!_touchReady && !(_touchReady = InitializeTouchInjection(1, 1))) { Log.Warn($"Касания недоступны: код {Marshal.GetLastWin32Error()}."); return; }
            if (_touching) { Touch(_lastTouch, TouchUp); _touching = false; }
            else _touching = Touch(Steady(), TouchDown);
        }
        Say(_touching ? "Палец на экране" : "Палец убран");
    }

    private void Release()
    {
        lock (_gate)
        {
            if (_held) { _held = false; Mouse(LeftUp); }
            if (_touching) { _touching = false; Touch(_lastTouch, TouchUp); }
        }
    }

    /// <summary>Windows снимает касание, если его долго не подтверждать, а в покое кадры не рисуются.</summary>
    public void KeepTouch() { lock (_gate) if (_touching) Touch(_lastTouch, TouchUpdate); }

    // ───────────── Экраны ─────────────

    public void ToggleGrab() => _ui.Post(_ =>
    {
        _usedAt = Now;
        if (_grab is { } done)
        {
            Drop();
            Say($"{done.Screen.Name}: на месте");
            return;
        }
        // Режим могли сменить, пока нажатие шло сюда: такой экран некому было бы отпустить.
        if (Mode != GazeMode.Move) return;
        if (_gaze is not { ScreenId: { } id } g || session.Workspace.Screens.FirstOrDefault(s => s.Id == id) is not { } screen) { Say("Посмотрите на экран"); return; }
        if (screen.HeadLocked)
        {
            // Закреплённый перед глазами встаёт в пространство там, где его сейчас видно.
            double max = SpaceLayout.MaxPitch(session.Workspace.Surface);
            (screen.HeadLocked, screen.Yaw, screen.Pitch) = (false, Math.Round(Math.IEEERemainder(screen.Yaw + g.YawDeg, 360), 2), Math.Round(Math.Clamp(screen.Pitch + g.PitchDeg, -max, max), 2));
        }
        _grab = new ScreenGrab(screen, g.YawDeg, g.PitchDeg);
        Log.Info("Экран взят взглядом.");
        if (session.Engine is { } e) e.Highlight = new(screen.Id, true);
        Tell();
    }, null);

    private void Drop()
    {
        if (_grab is not { } grab) return;
        _grab = null;
        Log.Info("Экран поставлен.");
        SpaceLayout.Resolve(grab.Screen, session.Workspace.Screens, session.Workspace.Surface);
        session.UpdateScene();
        if (session.Engine is { } e) e.Highlight = Mode == GazeMode.Move ? ScreenHighlight.Gaze : ScreenHighlight.None;
        Placed?.Invoke(grab.Screen);
    }

    public void NextAction() => _ui.Post(_ =>
    {
        _usedAt = Now;
        if (_grab is { } g && _gaze is { } gaze)
        {
            g.Next(gaze.YawDeg, gaze.PitchDeg);
            Tell();
        }
        else if (Under() is { } s)
        {
            (s.Roll, s.TiltX, s.TiltY) = (0, 0, 0);
            s.SetPixelPerfect(session.Workspace.FovDiagonal);
            Finish(s, "ровный, чёткий размер");
        }
    }, null);

    private void Resize(double factor) => _ui.Post(_ =>
    {
        _usedAt = Now;
        if ((_grab?.Screen ?? Under()) is not { } s) return;
        s.DiagonalInches = Math.Round(Math.Clamp(s.DiagonalInches * factor, 5, 600), 1);
        if (_grab is null) Finish(s, $"{s.DiagonalInches:F0}″"); else session.UpdateScene();
    }, null);

    private ScreenConfig? Under() => _gaze?.ScreenId is { } id ? session.Workspace.Screens.FirstOrDefault(s => s.Id == id) : null;

    private void Finish(ScreenConfig s, string text)
    {
        SpaceLayout.Resolve(s, session.Workspace.Screens, session.Workspace.Surface);
        session.UpdateScene();
        Placed?.Invoke(s);
        Say($"{s.Name}: {text}");
    }

    /// <summary>Из потока интерфейса, примерно 60 раз в секунду, пока экран взят.</summary>
    public void TickGrab()
    {
        if (Mode != GazeMode.Move && _grab is null) return;
        double idle = Now - _usedAt;
        if (_grab is { } gone && !session.Workspace.Screens.Contains(gone.Screen)) _grab = null;
        if (_grab is { } forgotten && idle > HoldSeconds)
        {
            _grab = null;
            forgotten.Cancel();
            session.UpdateScene();
            SetMode(GazeMode.Off, quiet: true);
            Log.Info("Взятый экран никто не поставил, возвращаю его на прежнее место.");
            Placed?.Invoke(forgotten.Screen);
            Say($"{forgotten.Screen.Name}: вернулся на прежнее место\nРасстановка выключена, кнопки снова обычные");
            return;
        }
        if (_grab is null && idle > IdleSeconds) { SetMode(GazeMode.Off); return; }
        if (_grab is not { } grab || _gaze is not { } g) return;
        // Подсказка не гаснет, пока экран в руке: иначе непонятно, почему он ходит за головой.
        if (Now - _toldAt > 3) Tell();
        grab.Update(g.YawDeg, g.PitchDeg, session.Workspace.Surface);
        session.UpdateScene();
    }

    private void Tell()
    {
        if (_grab is not { } g) return;
        _toldAt = Now;
        Say($"{g.Screen.Name} у вас в руке: {g.Action switch { GrabAction.Tilt => "голова его наклоняет", GrabAction.Distance => "вверх — дальше, вниз — ближе", _ => "голова его двигает" }}\n{(Config.Buttons ? "L+" : Key(HotkeyAction.GazeLeft))} поставить · {(Config.Buttons ? "L−" : Key(HotkeyAction.GazeRight))} {g.Action switch { GrabAction.Move => "наклон", GrabAction.Tilt => "расстояние", _ => "место" }} · {Key(HotkeyAction.GazeMove)} выйти");
    }

    private void Say(string text) { if (Config.Hints) _ui.Post(_ => Hint?.Invoke(text), null); }

    // ───────────── Ввод Windows ─────────────

    private const uint LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16;
    private const uint TouchDown = 0x10006, TouchUpdate = 0x20006, TouchUp = 0x40000;
    private (int X, int Y) _lastTouch;

    private static unsafe void Mouse(params ReadOnlySpan<uint> flags)
    {
        var input = new INPUT[9 + flags.Length];
        int n = 0;
        // Горячая клавиша ещё нажата: с Ctrl и Alt щелчок значил бы другое. Пустая клавиша не даёт Alt открыть меню.
        foreach (ushort key in new ushort[] { 0xA2, 0xA3, 0xA4, 0xA5, 0xA0, 0xA1 })
        {
            if (GetAsyncKeyState(key) >= 0) continue;
            if (n == 0) { input[n++] = Key(0xE8, 0); input[n++] = Key(0xE8, 2); }
            input[n++] = Key(key, 2);
        }
        foreach (uint f in flags) input[n++] = new INPUT { type = 0, mouse = new MOUSEINPUT { flags = f } };
        fixed (INPUT* p = input)
            if (SendInput((uint)n, p, sizeof(INPUT)) != n) Log.Warn($"Windows не приняла нажатие: код {Marshal.GetLastWin32Error()}.");
        static INPUT Key(ushort key, uint flags) => new() { type = 1, key = new KEYBDINPUT { vk = key, flags = flags } };
    }

    private unsafe bool Touch((int X, int Y) at, uint flags)
    {
        _lastTouch = at;
        var t = new TOUCH { pointerType = 2, flags = flags, x = at.X, y = at.Y, touchMask = 1, contact = new RECT { Left = at.X - 2, Top = at.Y - 2, Right = at.X + 2, Bottom = at.Y + 2 } };
        if (InjectTouchInput(1, &t)) return true;
        Log.Warn($"Касание не принято: код {Marshal.GetLastWin32Error()}.");
        _touching = false;
        return false;
    }

    private struct POINT { public int X, Y; }
    private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int x, y; public uint data, flags, time; public nint extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public nint extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mouse; [FieldOffset(8)] public KEYBDINPUT key; }

    /// <summary>POINTER_TOUCH_INFO, 144 байта.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct TOUCH
    {
        [FieldOffset(0)] public uint pointerType;
        [FieldOffset(12)] public uint flags;
        [FieldOffset(32)] public int x;
        [FieldOffset(36)] public int y;
        [FieldOffset(100)] public uint touchMask;
        [FieldOffset(104)] public RECT contact;
    }

    [DllImport("user32")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32", SetLastError = true)] private static extern unsafe uint SendInput(uint count, INPUT* inputs, int size);
    [DllImport("user32", SetLastError = true)] private static extern bool InitializeTouchInjection(uint contacts, uint mode);
    [DllImport("user32", SetLastError = true)] private static extern unsafe bool InjectTouchInput(uint count, TOUCH* contacts);
}
