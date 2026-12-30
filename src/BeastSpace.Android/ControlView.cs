using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Hardware;
using Android.Speech;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using BeastSpace.Core;
using BeastSpace.Platform;

using Axis = Android.Views.Axis;

using Orientation = Android.Widget.Orientation;

namespace BeastSpace.Droid;

/// <summary>Пульт компьютера на весь экран телефона: тачпад, лазерная указка, набор и голос, расстановка экранов. Мышь и клавиатура телефона идут туда же.</summary>
internal sealed class ControlView : LinearLayout
{
    public const int AskVoice = 8;
    private enum Tab { Pad, Laser, Text, Screens }

    private readonly MainActivity _activity;
    private readonly Hub _hub;
    private readonly FrameLayout _body;
    private readonly TextView _status;
    private readonly Laser _laser;
    private readonly Mouse _mouse;
    private Tab _tab = Tab.Pad;
    private EditText? _typing;
    private string _built = "", _selected = "";

    public ControlView(MainActivity activity, Hub hub, Action close) : base(activity)
    {
        (_activity, _hub) = (activity, hub);
        Orientation = Orientation.Vertical;
        Clickable = true;
        SetBackgroundColor(MainActivity.Back);
        SetPadding(Dp(8), Dp(36), Dp(8), Dp(8));
        _laser = new Laser(activity, hub);
        _mouse = new Mouse(activity, hub);
        AddView(Row(("Тачпад", () => Show(Tab.Pad)), ("Указка", () => Show(Tab.Laser)), ("Текст", () => Show(Tab.Text)), ("Экраны", () => Show(Tab.Screens)), ("✕", close)));
        AddView(_status = activity.Label("", 12));
        AddView(_body = new FrameLayout(activity), new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        // Невидимый приёмник захваченной мыши.
        AddView(_mouse, new LayoutParams(1, 1));
        Show(Tab.Pad);
        Refresh();
        Post(CaptureMouse);
    }

    private int Dp(double v) => _activity.Dp(v);

    private LinearLayout Row(params (string Text, Action Click)[] buttons)
    {
        var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        foreach (var (text, click) in buttons)
        {
            var b = _activity.Push(text, click);
            b.SetMinWidth(0);
            b.SetMinimumWidth(0);
            b.SetPadding(0, 0, 0, 0);
            row.AddView(b, new LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        }
        return row;
    }

    /// <summary>Кнопка мыши: пока палец держит, она нажата — так перетаскивают.</summary>
    private Button MouseButton(string text, int button)
    {
        var b = _activity.Push(text, () => { });
        b.Touch += (_, e) =>
        {
            var action = e.Event!.ActionMasked;
            if (action == MotionEventActions.Down) { b.PerformHapticFeedback(FeedbackConstants.VirtualKey); _hub.Input(InputKind.Button, button, 1); b.Pressed = true; }
            else if (action is MotionEventActions.Up or MotionEventActions.Cancel) { _hub.Input(InputKind.Button, button, 0); b.Pressed = false; }
            e.Handled = true;
        };
        return b;
    }

    private void Press(params int[] keys)
    {
        foreach (int k in keys) _hub.Input(InputKind.Key, k, 1);
        foreach (int k in keys.Reverse()) _hub.Input(InputKind.Key, k, 0);
    }

    private LinearLayout Keys()
    {
        var box = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        box.AddView(Row(("Esc", () => Press(0x1B)), ("Tab", () => Press(0x09)), ("⌫", () => Press(0x08)), ("Enter", () => Press(0x0D)), ("Win", () => Press(0x5B))));
        box.AddView(Row(("←", () => Press(0x25)), ("↑", () => Press(0x26)), ("↓", () => Press(0x28)), ("→", () => Press(0x27)), ("Alt+Tab", () => Press(0xA4, 0x09))));
        box.AddView(Row(("Копир.", () => Press(0xA2, 'C')), ("Вставить", () => Press(0xA2, 'V')), ("Отмена", () => Press(0xA2, 'Z')), ("Всё", () => Press(0xA2, 'A')), ("Язык", () => Press(0x5B, 0x20))));
        return box;
    }

    private void Show(Tab tab)
    {
        _tab = tab;
        _laser.Stop();
        ((InputMethodManager)_activity.GetSystemService(Context.InputMethodService)!).HideSoftInputFromWindow(WindowToken, 0);
        _typing = null;
        _built = "";
        _body.RemoveAllViews();
        var page = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        switch (tab)
        {
            case Tab.Pad:
                page.AddView(new Touchpad(_activity, _hub), new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
                var buttons = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
                buttons.AddView(MouseButton("Левая", 0), new LayoutParams(0, Dp(72), 2));
                buttons.AddView(MouseButton("Правая", 1), new LayoutParams(0, Dp(72), 1));
                page.AddView(buttons);
                page.AddView(_activity.Slider("Скорость", 0.5, 5, 0.1, _hub.Config.PointerSpeed, "", v => { _hub.Config.PointerSpeed = v; _hub.Save(); }));
                break;
            case Tab.Laser:
                page.AddView(_activity.Label("Направьте верх телефона на экран. Если луч уехал, посмотрите в точку, наведите на неё телефон и нажмите «Совместить».", 13));
                page.AddView(_activity.Push("Совместить со взглядом", _laser.Zero, true));
                page.AddView(MouseButton("Нажать (держать — тащить)", 0), new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 3));
                var more = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
                more.AddView(MouseButton("Правая", 1), new LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1));
                more.AddView(new Scroller(_activity, _hub), new LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1));
                page.AddView(more, new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 2));
                if (!_laser.Start()) page.AddView(_activity.Label("В этом телефоне нет датчика поворота.", 13));
                break;
            case Tab.Text:
                page.AddView(_activity.Label("Печатайте или диктуйте: всё сразу появляется на компьютере там, где стоит курсор.", 13));
                page.AddView(_typing = Typing(), new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
                page.AddView(_activity.Choice("Язык диктовки", [("ru-RU", "Русский"), ("pl-PL", "Polski"), ("en-US", "English")], _hub.Config.Voice, v => { _hub.Config.Voice = v; _hub.Save(); }));
                page.AddView(Row(("🎤 Сказать", Listen), ("Очистить поле", Clear)));
                page.AddView(Keys());
                break;
            case Tab.Screens:
                var scroll = new ScrollView(_activity);
                scroll.AddView(page);
                _body.AddView(scroll);
                Refresh();
                return;
        }
        _body.AddView(page);
    }

    // ───────────── Набор ─────────────

    private string _sent = "";

    private EditText Typing()
    {
        var box = new EditText(_activity) { Hint = "Пишите здесь…", Gravity = GravityFlags.Top };
        box.SetTextColor(Color.White);
        box.SetHintTextColor(Color.Gray);
        box.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences;
        _sent = "";
        box.TextChanged += (_, _) =>
        {
            // Клавиатура телефона переписывает слова задним числом: стираем на компьютере до первого различия и печатаем заново.
            string now = box.Text ?? "";
            int same = 0;
            while (same < now.Length && same < _sent.Length && now[same] == _sent[same]) same++;
            for (int i = same; i < _sent.Length; i++) if (!char.IsLowSurrogate(_sent[i])) Press(0x08);
            if (now.Length > same) _hub.Input(InputKind.Text, text: now[same..]);
            _sent = now;
        };
        return box;
    }

    /// <summary>Только поле телефона: на компьютере набранное остаётся.</summary>
    private void Clear()
    {
        if (_typing is not { } box) return;
        _sent = "";
        box.Text = "";
    }

    private void Listen()
    {
        var ask = new Intent(RecognizerIntent.ActionRecognizeSpeech).PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm)!.PutExtra(RecognizerIntent.ExtraLanguage, _hub.Config.Voice)!;
        try { _activity.StartActivityForResult(ask, AskVoice); }
        catch (ActivityNotFoundException) { Toast.MakeText(_activity, "На телефоне нет распознавания речи: используйте микрофон клавиатуры.", ToastLength.Long)!.Show(); }
    }

    public void Heard(string? text)
    {
        if (_typing is not { } box || string.IsNullOrWhiteSpace(text)) return;
        box.Append(box.Text is { Length: > 0 } old && !char.IsWhiteSpace(old[^1]) ? " " + text : text);
    }

    // ───────────── Внешние мышь и клавиатура ─────────────

    public bool Key(KeyEvent e)
    {
        // Экранную клавиатуру не трогаем: у неё свой путь через поле ввода.
        if (e.Device is not { IsVirtual: false } device || device.KeyboardType != InputKeyboardType.Alphabetic) return false;
        int key = KeyMap.Windows((int)e.KeyCode);
        if (key == 0) return false;
        if (e.Action == KeyEventActions.Down) _hub.Input(InputKind.Key, key, 1);
        else if (e.Action == KeyEventActions.Up) _hub.Input(InputKind.Key, key, 0);
        return true;
    }

    public void CaptureMouse()
    {
        if (!InputDevice.GetDeviceIds()!.Any(id => InputDevice.GetDevice(id) is { } d && d.SupportsSource(InputSourceType.Mouse))) return;
        _mouse.RequestFocus();
        _mouse.RequestPointerCapture();
    }

    // ───────────── Экраны ─────────────

    public void Refresh()
    {
        var s = _hub.Remote;
        string status = s is null ? "Жду компьютер. Если долго — обновите там BeastSpace." : $"{s.Name}: {s.Status}{(s.LatencyMs > 0 ? $" · задержка {s.LatencyMs:F0} мс" : "")}";
        if (_status.Text != status) _status.Text = status;
        if (_tab != Tab.Screens || s is null || (_body.GetChildAt(0) as ScrollView)?.GetChildAt(0) is not LinearLayout page) return;
        if (!s.Screens.Any(x => x.Id == _selected)) _selected = s.Screens.FirstOrDefault()?.Id ?? "";
        // Перестраиваем только при смене состава: иначе ползунок вырывался бы из-под пальца.
        string key = $"{s.Showing} {_selected} {s.Follow} {s.Sound} {string.Join(';', s.Screens.Select(x => $"{x.Id}{x.Name}{x.Width}{x.Height}{x.Scale}{x.Enabled}{x.HeadLocked}"))}";
        if (key == _built) return;
        _built = key;
        page.RemoveAllViews();
        Fill(page, s);
    }

    private void Fill(LinearLayout page, RemoteState s)
    {
        void Say(string op, double number = 0, string value = "", string id = "") => _hub.Command(op, id, value, number);
        page.AddView(Row((s.Showing ? "Убрать из очков" : "Вывести в очки", () => Say(s.Showing ? "stop" : "start")), ("Центр", () => Say("recenter")), ("Вернуть на места", () => Say("restore"))));
        page.AddView(_activity.Choice("Готовая раскладка", Layouts.All.Select(l => (l.Id, l.Name)).Prepend(("", "выбрать…")).ToList(), "", v => { if (v.Length > 0) Say("layout", value: v); }));
        page.AddView(Row(("+ Монитор", () => Say("add")), ("Все ближе", () => Say("scale", 1 / 1.1)), ("Все дальше", () => Say("scale", 1.1))));
        page.AddView(_activity.Label("Экраны — нажмите, чтобы настроить", 14));
        foreach (var x in s.Screens)
        {
            var b = _activity.Push($"{(x.Id == _selected ? "▶ " : "")}{x.Name}{(x.Virtual ? "" : " (настоящий)")} · {x.Width}×{x.Height}{(x.Enabled ? "" : " · выключен")}", () => { _selected = x.Id; _built = ""; Refresh(); }, x.Id == _selected);
            page.AddView(b);
        }
        if (s.Screens.FirstOrDefault(x => x.Id == _selected) is { } one)
        {
            void Set(string what, double number = 0) => Say("set", number, what, one.Id);
            page.AddView(_activity.Push("Поставить туда, куда смотрю", () => Set("here"), true));
            page.AddView(Row(("◀", () => Set("yaw", -10)), ("▲", () => Set("pitch", 5)), ("▼", () => Set("pitch", -5)), ("▶", () => Set("yaw", 10))));
            page.AddView(_activity.Slider("Расстояние", 0.5, 6, 0.1, one.Distance, " м", v => Set("distance", v)));
            page.AddView(_activity.Slider("Диагональ", 20, 200, 1, one.Diagonal, "″", v => Set("diagonal", v)));
            page.AddView(_activity.Slider("Изогнутость", 0, 100, 5, one.Curvature, " %", v => Set("curvature", v)));
            if (one.Virtual)
            {
                page.AddView(_activity.Label("Разрешение", 14));
                page.AddView(Row(("1080p", () => Set("size", 1080)), ("1440p", () => Set("size", 1440)), ("4K", () => Set("size", 2160)), ("Верт.", () => Set("size", 1920))));
                page.AddView(_activity.Label($"Масштаб Windows (сейчас {one.Scale} %)", 14));
                page.AddView(Row(("100", () => Set("scale", 100)), ("125", () => Set("scale", 125)), ("150", () => Set("scale", 150)), ("200", () => Set("scale", 200))));
            }
            page.AddView(Row((one.HeadLocked ? "Отпустить в пространство" : "Закрепить перед глазами", () => Set("locked", one.HeadLocked ? 0 : 1)), (one.Enabled ? "Выключить" : "Включить", () => Set("enabled", one.Enabled ? 0 : 1)), ("Удалить", () => Say("remove", id: one.Id))));
        }
        page.AddView(_activity.Label("Общее", 17));
        page.AddView(_activity.Choice("Поведение", [(0, "Закреплены в пространстве"), (1, "Плавно следуют за взглядом"), (2, "Жёстко перед глазами")], s.Follow, v => Say("follow", v)));
        page.AddView(_activity.Push(s.Sound ? "Звук в очки: включён" : "Звук в очки: выключен", () => Say("sound", s.Sound ? 0 : 1)));
        page.AddView(_activity.Choice("Качество потока", [(0, "Авто: дома 80, VPN 20 Мбит/с"), (10, "10 Мбит/с — мобильный интернет"), (20, "20 Мбит/с"), (40, "40 Мбит/с"), (80, "80 Мбит/с"), (150, "150 Мбит/с — 5 ГГц рядом")], _hub.Config.Bitrate,
            v => { _hub.Config.Bitrate = v; _hub.Save(); Say("bitrate", v > 0 ? v : _hub.AutoBitrate); }));
        page.AddView(_activity.Slider("Сглаживание", 0, 100, 5, s.Smoothing, " %", v => Say("smoothing", v)));
        page.AddView(_activity.Slider("Упреждение", 0, 60, 1, s.PredictionMs, " мс", v => Say("prediction", v)));
        page.AddView(_activity.Slider("Расстояние между зрачками", 58, 72, 0.5, s.IpdMm, " мм", v => Say("ipd", v)));
        page.AddView(_activity.Slider("Поле зрения", 40, 75, 0.1, s.Fov, "°", v => Say("fov", v)));
    }

    // ───────────── Жизнь ─────────────

    public void Pause() => _laser.Stop();
    public void Resume() { if (_tab == Tab.Laser) _laser.Start(); }

    public void Close()
    {
        _laser.Stop();
        _mouse.ReleasePointerCapture();
        for (int b = 0; b < 3; b++) _hub.Input(InputKind.Button, b, 0);
        ((InputMethodManager)_activity.GetSystemService(Context.InputMethodService)!).HideSoftInputFromWindow(WindowToken, 0);
    }

    /// <summary>Захваченная мышь присылает сдвиги, а не положение: курсор Android не мешает.</summary>
    private sealed class Mouse : View
    {
        private readonly Hub _hub;
        private float _x, _y, _wheelX, _wheelY;
        private int _buttons;

        public Mouse(Context c, Hub hub) : base(c) { _hub = hub; Focusable = true; FocusableInTouchMode = true; }

        public override bool OnCapturedPointerEvent(MotionEvent? e)
        {
            if (e is null) return false;
            _x += e.GetAxisValue(Axis.X); _y += e.GetAxisValue(Axis.Y);
            for (int i = 0; i < e.HistorySize; i++) { _x += e.GetHistoricalAxisValue(Axis.X, i); _y += e.GetHistoricalAxisValue(Axis.Y, i); }
            int dx = (int)_x, dy = (int)_y;
            if (dx != 0 || dy != 0) { _hub.Input(InputKind.Move, dx, dy); _x -= dx; _y -= dy; }
            if (e.ActionMasked == MotionEventActions.Scroll)
            {
                _wheelX += e.GetAxisValue(Axis.Hscroll) * 120; _wheelY += e.GetAxisValue(Axis.Vscroll) * 120;
                int wx = (int)_wheelX, wy = (int)_wheelY;
                if (wx != 0 || wy != 0) { _hub.Input(InputKind.Wheel, wx, wy); _wheelX -= wx; _wheelY -= wy; }
            }
            int now = (int)e.ButtonState;
            foreach (var (mask, button) in new[] { ((int)MotionEventButtonState.Primary, 0), ((int)MotionEventButtonState.Secondary, 1), ((int)MotionEventButtonState.Tertiary, 2) })
                if (((now ^ _buttons) & mask) != 0) _hub.Input(InputKind.Button, button, (now & mask) != 0 ? 1 : 0);
            _buttons = now;
            return true;
        }
    }

    /// <summary>Один палец — курсор, касание — щелчок, два пальца — прокрутка и правый щелчок, двойное касание с удержанием — перетаскивание.</summary>
    private sealed class Touchpad : View
    {
        private readonly Hub _hub;
        private float _x, _y, _restX, _restY, _travel;
        private long _downAt, _tappedAt;
        private int _fingers;
        private bool _dragging;

        public Touchpad(Context c, Hub hub) : base(c)
        {
            _hub = hub;
            SetBackgroundColor(Color.Rgb(0x23, 0x27, 0x2F));
        }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e is null) return false;
            float density = Resources!.DisplayMetrics!.Density;
            // Середина всех пальцев: при добавлении и снятии пальца отсчёт берётся заново, чтобы курсор не прыгал.
            float x = 0, y = 0;
            for (int i = 0; i < e.PointerCount; i++) { x += e.GetX(i) / e.PointerCount; y += e.GetY(i) / e.PointerCount; }
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    (_x, _y, _travel, _fingers, _downAt) = (x, y, 0, 1, e.EventTime);
                    if (e.EventTime - _tappedAt < 250) { _dragging = true; _hub.Input(InputKind.Button, 0, 1); PerformHapticFeedback(FeedbackConstants.LongPress); }
                    break;
                case MotionEventActions.PointerDown or MotionEventActions.PointerUp:
                    _fingers = Math.Max(_fingers, e.PointerCount);
                    (_x, _y) = (float.NaN, float.NaN);
                    break;
                case MotionEventActions.Move:
                    if (float.IsNaN(_x)) { (_x, _y) = (x, y); break; }
                    float dx = (x - _x) / density, dy = (y - _y) / density;
                    (_x, _y) = (x, y);
                    _travel += MathF.Abs(dx) + MathF.Abs(dy);
                    if (e.PointerCount >= 2)
                    {
                        _restX -= dx * 4; _restY += dy * 4;
                        int wx = (int)_restX, wy = (int)_restY;
                        if (wx != 0 || wy != 0) { _hub.Input(InputKind.Wheel, wx, wy); _restX -= wx; _restY -= wy; }
                    }
                    else if (_fingers == 1)
                    {
                        // Медленно — точно, быстро — далеко.
                        float gain = (float)_hub.Config.PointerSpeed * (1 + MathF.Min(2, MathF.Sqrt(dx * dx + dy * dy) / 8));
                        _restX += dx * gain; _restY += dy * gain;
                        int mx = (int)_restX, my = (int)_restY;
                        if (mx != 0 || my != 0) { _hub.Input(InputKind.Move, mx, my); _restX -= mx; _restY -= my; }
                    }
                    break;
                case MotionEventActions.Up:
                    bool tap = e.EventTime - _downAt < 250 && _travel < 12;
                    if (_dragging) { _dragging = false; _hub.Input(InputKind.Button, 0, 0); if (tap) Tap(0); _tappedAt = 0; }
                    else if (tap) { Tap(_fingers >= 2 ? 1 : 0); _tappedAt = _fingers == 1 ? e.EventTime : 0; }
                    break;
                case MotionEventActions.Cancel:
                    if (_dragging) { _dragging = false; _hub.Input(InputKind.Button, 0, 0); }
                    break;
            }
            return true;
        }

        private void Tap(int button)
        {
            _hub.Input(InputKind.Button, button, 1);
            _hub.Input(InputKind.Button, button, 0);
        }
    }

    /// <summary>Полоса прокрутки для режима указки.</summary>
    private sealed class Scroller : TextView
    {
        private readonly Hub _hub;
        private float _y;

        public Scroller(Context c, Hub hub) : base(c)
        {
            (_hub, Text, Gravity) = (hub, "⇕ прокрутка", GravityFlags.Center);
            SetTextColor(Color.White);
            SetBackgroundColor(Color.Rgb(0x23, 0x27, 0x2F));
        }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e is null) return false;
            if (e.ActionMasked == MotionEventActions.Move)
            {
                int wheel = (int)((e.GetY() - _y) / Resources!.DisplayMetrics!.Density * 4);
                if (wheel == 0) return true;
                _hub.Input(InputKind.Wheel, 0, wheel);
            }
            _y = e.GetY();
            return true;
        }
    }

    /// <summary>Поворот телефона без магнитометра: металл и компьютеры рядом его не сбивают.</summary>
    private sealed class Laser(Context context, Hub hub) : Java.Lang.Object, ISensorEventListener
    {
        private readonly SensorManager _sensors = (SensorManager)context.GetSystemService(Context.SensorService)!;
        private bool _on, _zero = true;
        private long _sentAt;

        public bool Start()
        {
            if (_on) return true;
            if (_sensors.GetDefaultSensor(SensorType.GameRotationVector) is not { } sensor) return false;
            _zero = true;
            return _on = _sensors.RegisterListener(this, sensor, SensorDelay.Game);
        }

        public void Stop()
        {
            if (!_on) return;
            _on = false;
            _sensors.UnregisterListener(this);
        }

        public void Zero() => _zero = true;

        public void OnAccuracyChanged(Sensor? sensor, SensorStatus accuracy) { }

        public void OnSensorChanged(SensorEvent? e)
        {
            if (!_on || e?.Values is not { Count: >= 3 } v || System.Environment.TickCount64 - _sentAt < 8) return;
            _sentAt = System.Environment.TickCount64;
            float w = v.Count > 3 ? v[3] : MathF.Sqrt(MathF.Max(0, 1 - v[0] * v[0] - v[1] * v[1] - v[2] * v[2]));
            var (yaw, pitch) = Pointing.Angles(new System.Numerics.Quaternion(v[0], v[1], v[2], w));
            hub.Input(_zero ? InputKind.PointZero : InputKind.Point, (int)Math.Round(yaw * 100), (int)Math.Round(pitch * 100));
            _zero = false;
        }
    }
}
