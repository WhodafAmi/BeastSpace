using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Usb;
using Android.Media.Projection;
using Android.OS;
using Android.Views;
using Android.Widget;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;

using Orientation = Android.Widget.Orientation;

namespace BeastSpace.Droid;

[Activity(Label = "BeastSpace", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.Density | ConfigChanges.UiMode)]
[IntentFilter([UsbManager.ActionUsbDeviceAttached])]
[MetaData(UsbManager.ActionUsbDeviceAttached, Resource = "@xml/glasses")]
public sealed class MainActivity : Activity
{
    private const int AskProjection = 7;
    internal static readonly Color Back = Color.Rgb(0x16, 0x19, 0x1F), Card = Color.Rgb(0x23, 0x27, 0x2F), Ink = Color.Rgb(0xEE, 0xF1, 0xF5), Soft = Color.Rgb(0x9A, 0xA4, 0xB2), Accent = Color.Rgb(0x2D, 0x9C, 0xFF), Warn = Color.Rgb(0xFF, 0xB0, 0x3A), Good = Color.Rgb(0x4D, 0xD8, 0x7A);
    private readonly Handler _ui = new(Looper.MainLooper!);
    private Hub? _hub;
    private LinearLayout _page = null!, _computers = null!, _levels = null!;
    private TextView _status = null!, _detail = null!, _bridge = null!, _calibration = null!, _screenState = null!;
    private Button _screenButton = null!, _release = null!, _pocketButton = null!;
    private string _listed = "";
    private bool _levelsFor;
    private PairQuestion? _asked;
    private FrameLayout _root = null!;
    private View? _pocket;
    private ControlView? _control;
    private Button _remote = null!, _allow = null!;
    private CheckBox _anchor = null!;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        // Поддельные очки включаются только в эмуляторе: на настоящем телефоне чужое приложение не должно их подсунуть.
        if (Build.Hardware is "ranchu" or "goldfish" && Intent?.GetStringExtra("demo") is { } demo) Hub.Start(this, demo);
        Build_();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted) RequestPermissions([Manifest.Permission.PostNotifications], 1);
        GlassesService.Start(this);
        Attach();
    }

    private void Attach()
    {
        if (_hub is not null) return;
        if (Hub.Current is not { } hub) { _ui.PostDelayed(Attach, 100); return; }
        _hub = hub;
        hub.Activity = this;
        hub.Changed += OnChanged;
        FillScreenOptions();
        Refresh();
        _ui.PostDelayed(Tick, 500);
    }

    private void OnChanged() => _ui.Post(Refresh);
    private void Tick() { if (_hub is null) return; Refresh(); _ui.PostDelayed(Tick, 500); }

    protected override void OnDestroy()
    {
        if (_hub is { } h) { h.Changed -= OnChanged; if (ReferenceEquals(h.Activity, this)) h.Activity = null; }
        _hub = null;
        base.OnDestroy();
    }

    // ───────────── Вид ─────────────

    internal int Dp(double v) => (int)(v * Resources!.DisplayMetrics!.Density + 0.5);

    internal TextView Label(string text, float size = 15, Color? color = null, bool bold = false)
    {
        var t = new TextView(this) { Text = text };
        t.SetTextSize(Android.Util.ComplexUnitType.Sp, size);
        t.SetTextColor(color ?? Ink);
        if (bold) t.SetTypeface(null, TypefaceStyle.Bold);
        t.SetPadding(0, Dp(3), 0, Dp(3));
        return t;
    }

    internal Button Push(string text, Action click, bool accent = false)
    {
        var b = new Button(this) { Text = text };
        b.SetAllCaps(false);
        b.SetTextColor(accent ? Color.White : Ink);
        b.BackgroundTintList = ColorStateList.ValueOf(accent ? Accent : Color.Rgb(0x3A, 0x41, 0x4D));
        b.Click += (_, _) => click();
        return b;
    }

    private LinearLayout Section(string title)
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var back = new GradientDrawable();
        back.SetColor(Card);
        back.SetCornerRadius(Dp(12));
        box.Background = back;
        box.SetPadding(Dp(16), Dp(12), Dp(16), Dp(14));
        box.AddView(Label(title, 17, bold: true));
        _page.AddView(box, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(12) });
        return box;
    }

    internal LinearLayout Slider(string title, double min, double max, double step, double value, string unit, Action<double> set)
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        string Show(double v) => $"{title}: {v.ToString(step >= 1 ? "0" : step >= 0.1 ? "0.0" : "0.00")}{unit}";
        var label = Label(Show(value), 14, Soft);
        var bar = new SeekBar(this) { Max = (int)Math.Round((max - min) / step), Progress = (int)Math.Round((value - min) / step) };
        bar.ProgressChanged += (_, e) => { if (!e.FromUser) return; double v = min + e.Progress * step; label.Text = Show(v); set(v); };
        box.AddView(label);
        box.AddView(bar);
        return box;
    }

    internal LinearLayout Choice<T>(string title, IReadOnlyList<(T Value, string Name)> items, T value, Action<T> set)
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.AddView(Label(title, 14, Soft));
        int now = Math.Max(0, items.ToList().FindIndex(i => EqualityComparer<T>.Default.Equals(i.Value, value)));
        Button b = null!;
        b = Push(items[now].Name, () => new AlertDialog.Builder(this).SetTitle(title)!.SetItems(items.Select(i => i.Name).ToArray(), (_, e) => { b.Text = items[e.Which].Name; set(items[e.Which].Value); })!.Show());
        box.AddView(b);
        return box;
    }

    private LinearLayout _options = null!;

    private void Build_()
    {
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Back);
        var scroll = new ScrollView(this);
        _page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _page.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14));
        scroll.AddView(_page);
        _root.AddView(scroll);
        SetContentView(_root);
        // С Android 15 окно заходит под строку состояния: отступаем сами.
        scroll.SetOnApplyWindowInsetsListener(new Insets(scroll));

        var glasses = Section("Очки");
        glasses.AddView(_status = Label("Запускаюсь…", 16));
        glasses.AddView(_detail = Label("", 13, Soft));
        glasses.AddView(_allow = Push("Разрешить доступ к очкам", () => _hub?.AskAgain(), true));
        var anchor = _anchor = new CheckBox(this) { Text = "Экран держат сами очки: ровно, как без программы. Виден монитор, где мышь. Закрепление включается кнопкой очков.", Checked = _hub?.Config.GlassesAnchor ?? true };
        anchor.SetTextColor(Soft);
        anchor.CheckedChange += (_, e) => { if (_hub is { } h) { h.Config.GlassesAnchor = e.IsChecked; h.Save(); } };
        glasses.AddView(anchor);
        glasses.AddView(_levels = new LinearLayout(this) { Orientation = Orientation.Vertical });

        var pc = Section("Компьютер");
        pc.AddView(_bridge = Label("", 14, Soft));
        pc.AddView(_computers = new LinearLayout(this) { Orientation = Orientation.Vertical });
        pc.AddView(_remote = Push("Пульт: тачпад, указка, клавиатура, экраны", OpenControl, true));
        pc.AddView(Push("Подключиться по адресу (VPN)", AskAddress));
        pc.AddView(_release = Push("Забрать очки", () => _hub?.Host.Release()));
        pc.AddView(Push("Код для подключения вручную", ShowCode));

        var phone = Section("Экран телефона в очках");
        phone.AddView(Label("Телефон без компьютера: его экран висит перед вами большим монитором и остаётся на месте, когда вы поворачиваете голову.", 13, Soft));
        phone.AddView(_screenState = Label("", 13, Warn));
        phone.AddView(_screenButton = Push("Показать экран телефона", ToggleScreen, true));
        phone.AddView(Push("Центр", () => _hub?.Scene?.Recenter()));
        phone.AddView(_options = new LinearLayout(this) { Orientation = Orientation.Vertical });

        var calibration = Section("Калибровка");
        calibration.AddView(_calibration = Label("", 13, Soft));
        calibration.AddView(Push("Откалибровать гироскоп", () => new GyroDialog(this, _hub).Show()));
        calibration.AddView(Label("Полный оборот, горизонт и поле зрения измеряет мастер на компьютере: «Слежение» → «Калибровка». Поправки датчика он сохранит в этом телефоне.", 13, Soft));

        var pocket = Section("В кармане");
        pocket.AddView(Label("Пока очками пользуется компьютер, экран телефона гасить нельзя: вместе с ним погаснут и очки. Этот режим делает его чёрным и не слушает случайных касаний.", 13, Soft));
        pocket.AddView(_pocketButton = Push("Чёрный экран", EnterPocket));

        var about = Section("О программе");
        about.AddView(Label($"BeastSpace {Hub.Version(this)}", 13, Soft));
        about.AddView(Push("Отправить журнал", ShareLog));
        about.AddView(Push("Новые версии", () => StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse("https://github.com/WhodafAmi/BeastSpace/releases/latest")))));
        about.AddView(Push("Остановить и выйти", () => { StopService(new Intent(this, typeof(GlassesService))); FinishAndRemoveTask(); }));
    }

    private sealed class Insets(View view) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var i = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                view.SetPadding(i.Left, i.Top, i.Right, i.Bottom);
            }
#pragma warning disable CA1422
            else view.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            return insets;
        }
    }

    private void FillScreenOptions()
    {
        var c = _hub!.Config.Screen;
        Action<double> D(Action<double> set) => v => { set(v); _hub?.Save(); };
        _options.RemoveAllViews();
        _options.AddView(Slider("Расстояние", 0.5, 6, 0.1, c.Distance, " м", D(v => c.Distance = v)));
        _options.AddView(Slider("Диагональ", 20, 200, 1, c.DiagonalInches, "″", D(v => c.DiagonalInches = v)));
        _options.AddView(Slider("Изогнутость", 0, 100, 5, c.Curvature, " %", D(v => c.Curvature = v)));
        _options.AddView(Slider("Упреждение движения", 0, 60, 1, c.PredictionMs, " мс", D(v => c.PredictionMs = v)));
        _options.AddView(Choice("Картинка на экране", Enum.GetValues<ScreenContent>().Select(x => (x, StereoContent.Name(x))).ToList(), c.Content, v => { c.Content = v; _hub?.Save(); }));
        _options.AddView(Choice("Поведение", [(FollowMode.Anchored, "Закреплён в пространстве"), (FollowMode.SmoothFollow, "Плавно следует за взглядом"), (FollowMode.HeadLocked, "Жёстко перед глазами")], c.Follow, v => { c.Follow = v; _hub?.Save(); }));
        _options.AddView(Choice("Фон", [(SpaceBackground.None, "Нет — видно комнату"), (SpaceBackground.Stars, "Звёздное небо"), (SpaceBackground.Sunset, "Закат над морем"), (SpaceBackground.Mountains, "Горы"), (SpaceBackground.Grid, "Тёмная комната с сеткой")], c.Background, v => { c.Background = v; _hub?.Save(); }));
        _options.AddView(Slider("Поле зрения", 40, 75, 0.1, c.Fov, "°", D(v => c.Fov = v)));
    }

    // ───────────── Состояние ─────────────

    /// <summary>Тот же текст заново не ставим: иначе экран перерисовывается, а программа чтения с экрана повторяет его вслух.</summary>
    private static void Put(TextView view, string text) { if (view.Text != text) view.Text = text; }

    private void Refresh()
    {
        if (_hub is not { } h) return;
        var g = h.Glasses;
        if (_anchor.Checked != h.Config.GlassesAnchor) _anchor.Checked = h.Config.GlassesAnchor;
        var display = AndroidHost.GlassesDisplay(this);
        string picture = display is null ? "дисплея не видно" : GlassesOutput.BestMode(display) is var m ? $"{m.PhysicalWidth}×{m.PhysicalHeight}, {m.RefreshRate:F0} Гц" : "";
        Put(_status, g is null ? "Подключите VITURE Beast кабелем USB-C" : g.BiasReady ? "✓ Beast подключены" : "Beast подключены, гироскоп не откалиброван");
        _status.SetTextColor(g is null ? Soft : g.BiasReady ? Good : Warn);
        Put(_detail, g is null
            ? $"{(display is null ? "Дисплея очков не видно." : $"Внешний дисплей есть ({picture}).")} {h.GlassesProblem}"
            : $"Датчики {g.ImuRate:F0} Гц, {g.Temperature:F0} °C · картинка: {picture}{(display is null ? ". Телефону нужен видеовыход по USB-C (DisplayPort Alt Mode)." : "")}");
        if (h.DexOn)
        {
            Put(_status, "Выключите Samsung DeX");
            _status.SetTextColor(Warn);
            Put(_detail, "DeX занимает очки: вместо картинки BeastSpace на них рабочий стол телефона. Опустите шторку и нажмите плитку «DeX», чтобы выключить его.");
        }
        _allow.Visibility = g is null ? ViewStates.Visible : ViewStates.Gone;
        if (g is not null != _levelsFor) { _levelsFor = g is not null; _levels.RemoveAllViews(); if (g is not null) FillLevels(g); }

        var stats = h.Host.Viewer?.Stats;
        Put(_bridge, h.Host.Client is not null
            ? $"Очками пользуется {h.Host.ClientName}.{(stats is null ? " Жду картинку." : $" В очках {stats.Fps:F0} кадр/с, с компьютера {stats.DecodedFps:F0}, опозданий {h.Host.Viewer?.Stalls}.")}"
            : g is null ? "Сначала подключите очки." : "Откройте BeastSpace на компьютере в той же сети и выберите там этот телефон — или отдайте очки отсюда.");
        _remote.Visibility = _release.Visibility = h.Host.Client is null ? ViewStates.Gone : ViewStates.Visible;
        if (h.Host.Client is null) CloseControl(); else _control?.Refresh();
        string listed = string.Join(';', h.Network.Devices.Select(d => d.Key)) + h.Host.ClientId + (g is not null) + string.Join(';', h.Config.Computers.Select(c => c.Id + c.Name));
        if (listed != _listed) { _listed = listed; FillComputers(h, g is not null); }

        Put(_screenState, h.SceneError);
        _screenState.Visibility = h.SceneError.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        Put(_screenButton, h.Scene is null ? "Показать экран телефона" : "Убрать экран телефона из очков");
        var c = h.Config.Glasses;
        var gyro = c.Calibrated?.FirstOrDefault(r => r.Step == CalibrationStep.Gyro);
        Put(_calibration, $"Гироскоп: {(gyro is null ? "мастер ещё не проходили" : $"{gyro.When:dd.MM HH:mm} — {gyro.Text}")}\nПоправки: поворот ×{c.YawScale:F4}, горизонт {c.RollDeg:F1}°");
        if (h.Busy) Window!.AddFlags(WindowManagerFlags.KeepScreenOn); else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
        bool given = h.Host.Client is not null;
        _pocketButton.Enabled = given;
        if (!given && _pocket is not null) LeavePocket();
        if (h.Question is { } q && !ReferenceEquals(q, _asked)) { _asked = q; LeavePocket(); AskPair(q); }
    }

    private void FillComputers(Hub h, bool glasses)
    {
        _computers.RemoveAllViews();
        // Другой телефон рисовать для очков не умеет, но в списке он от компьютера не отличается: откажет сам.
        foreach (var d in h.Network.Devices)
        {
            bool mine = d.Id == h.Host.ClientId;
            _computers.AddView(Label($"{d.Name}{(mine ? " — подключён" : "")}", 15, mine ? Good : Ink));
            if (!mine && glasses) _computers.AddView(Push("Отдать очки", () => Give(d), true));
        }
        foreach (var c in h.Config.Computers.Where(c => h.Network.Devices.All(d => d.Id != c.Id)))
        {
            bool mine = c.Id == h.Host.ClientId;
            _computers.AddView(Label($"{(c.Name.Length > 0 ? c.Name : c.Addresses[0])} — {(mine ? "подключён" : "запомнен")}", 15, mine ? Good : Ink));
            if (glasses && h.Host.Client is null) _computers.AddView(Push("Подключиться (и через VPN)", () => Connect(c), true));
        }
        if (h.Network.Devices.Count == 0 && h.Config.Computers.Count == 0) _computers.AddView(Label("В этой сети компьютеров с BeastSpace пока не видно.", 13, Soft));
    }

    private async void FillLevels(GlassesLink g)
    {
        int brightness = await g.GetAsync(VitureProtocol.GetBrightness), film = await g.GetAsync(VitureProtocol.GetFilm), volume = await g.GetAsync(VitureProtocol.GetVolume), mode = await g.GetAsync(VitureProtocol.GetNativeDisplayMode);
        if (_hub is null || !ReferenceEquals(_hub.Glasses, g)) return;
        _levels.RemoveAllViews();
        if (brightness >= 0) _levels.AddView(Slider("Яркость", 0, VitureProtocol.MaxBrightness, 1, brightness, "", v => _ = g.SetAsync(VitureProtocol.SetBrightness, (byte)v, 0)));
        if (film >= 0) _levels.AddView(Slider("Затемнение линз", 0, VitureProtocol.MaxFilm, 1, film, "", v => _ = g.SetAsync(VitureProtocol.SetFilm, (byte)v)));
        if (volume >= 0) _levels.AddView(Slider("Громкость", 0, VitureProtocol.MaxVolume, 1, volume, "", v => _ = g.SetAsync(VitureProtocol.SetVolume, (byte)v, 0)));
        if (mode >= 0) _levels.AddView(Choice("Видеорежим", VitureProtocol.VideoModes.Select(m => (m.Code, m.Name)).ToList(), (byte)mode, v => _ = g.SetAsync(VitureProtocol.SetNativeDisplayMode, v)));
    }

    // ───────────── Действия ─────────────

    private void Tell(string text) => new AlertDialog.Builder(this).SetMessage(text)!.SetPositiveButton("Понятно", (_, _) => { })!.Show();

    private void ShowCode()
    {
        if (_hub is not { } h) return;
        new AlertDialog.Builder(this).SetTitle("Код этого телефона")!.SetMessage($"{h.Host.Code}\n\nВведите его на компьютере: «Мост» → «Подключиться по коду». Кто знает код, сможет взять ваши очки, поэтому никому его не показывайте.")!.SetPositiveButton("Закрыть", (_, _) => { })!.Show();
    }

    private void Give(BridgeDevice device) => Link(device.Name, (h, digits, cancel) => h.GiveAsync(device, digits, cancel));
    private void Connect(SavedComputer c) => Link(c.Name.Length > 0 ? c.Name : c.Addresses[0], (h, digits, cancel) => h.ConnectAsync(c, digits, cancel));

    private void AskAddress()
    {
        if (_hub is not { } h) return;
        if (h.Glasses is null) { Tell("Сначала подключите очки."); return; }
        var box = new EditText(this) { Hint = "например 100.101.102.103" };
        box.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri;
        new AlertDialog.Builder(this).SetTitle("Адрес компьютера")!.SetMessage("Адрес в VPN или домашней сети. Первый раз на компьютере нужно разрешить подключение.")!.SetView(box)!
            .SetPositiveButton("Подключиться", (_, _) => { if (box.Text?.Trim() is { Length: > 0 } a) Connect(new SavedComputer { Addresses = [a] }); })!.SetNegativeButton("Отмена", (_, _) => { })!.Show();
    }

    private void OpenControl()
    {
        if (_hub is not { } h || _control is not null) return;
        _control = new ControlView(this, h, CloseControl);
        _root.AddView(_control);
        RequestedOrientation = ScreenOrientation.Portrait;
    }

    private void CloseControl()
    {
        if (_control is null) return;
        _control.Close();
        _root.RemoveView(_control);
        _control = null;
        RequestedOrientation = ScreenOrientation.Unspecified;
    }

    public override bool DispatchKeyEvent(KeyEvent? e) => e is not null && _control?.Key(e) == true || base.DispatchKeyEvent(e);

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) _control?.CaptureMouse();
    }

    protected override void OnPause() { _control?.Pause(); base.OnPause(); }
    protected override void OnResume() { base.OnResume(); _control?.Resume(); }

    private async void Link(string name, Func<Hub, Action<string>, CancellationToken, Task> connect)
    {
        if (_hub is not { } h) return;
        using var cancel = new CancellationTokenSource();
        var dialog = new AlertDialog.Builder(this).SetTitle(name)!.SetMessage("Подключаюсь…")!.SetNegativeButton("Отмена", (_, _) => cancel.Cancel())!.SetCancelable(false)!.Show()!;
        try { await connect(h, digits => _ui.Post(() => dialog.SetMessage($"Сверьте цифры на компьютере и разрешите там подключение:\n\n{digits}")), cancel.Token); }
        catch (Exception e) when (cancel.IsCancellationRequested) { Log.Info($"Отдать очки: отменено ({e.GetType().Name})."); }
        catch (Exception e) { Log.Warn($"Отдать очки: {e.Message}"); if (!IsFinishing) Tell(e.Message); }
        if (!IsDestroyed) dialog.Dismiss();
    }

    private void AskPair(PairQuestion q)
    {
        var dialog = new AlertDialog.Builder(this).SetTitle($"Отдать очки компьютеру «{q.Request.Name}»?")!
            .SetMessage($"Адрес {q.Request.Address}\n\nЦифры на том компьютере должны совпадать:\n\n{q.Request.Digits}")!
            .SetPositiveButton("Совпадают, отдать", (_, _) => q.Answer.TrySetResult(true))!.SetNegativeButton("Нет", (_, _) => q.Answer.TrySetResult(false))!.SetCancelable(false)!.Show()!;
        q.Answer.Task.ContinueWith(_ => _ui.Post(() => { if (!IsDestroyed && dialog.IsShowing) dialog.Dismiss(); }), TaskScheduler.Default);
    }

    private void ToggleScreen()
    {
        if (_hub is not { } h) return;
        if (h.Scene is not null) { h.HidePhone(); return; }
        if (AndroidHost.GlassesDisplay(this) is null) { Tell("Дисплея очков не видно. Телефону нужен видеовыход по USB-C (DisplayPort Alt Mode), а очки должны быть подключены кабелем."); return; }
        if (!GlassesOutput.CanOverlay(this))
        {
            new AlertDialog.Builder(this).SetMessage("Чтобы картинка оставалась в очках, пока вы пользуетесь другими приложениями, разрешите BeastSpace показ поверх других приложений и вернитесь сюда.")!
                .SetPositiveButton("Открыть настройки", (_, _) => StartActivity(new Intent(Android.Provider.Settings.ActionManageOverlayPermission, Android.Net.Uri.Parse($"package:{PackageName}"))))!.SetNegativeButton("Отмена", (_, _) => { })!.Show();
            return;
        }
        StartActivityForResult(((MediaProjectionManager)GetSystemService(MediaProjectionService)!).CreateScreenCaptureIntent()!, AskProjection);
    }

    protected override void OnActivityResult(int request, Result result, Intent? data)
    {
        base.OnActivityResult(request, result, data);
        if (request == ControlView.AskVoice && result == Result.Ok) _control?.Heard(data?.GetStringArrayListExtra(Android.Speech.RecognizerIntent.ExtraResults)?.FirstOrDefault());
        if (request == AskProjection && result == Result.Ok && data is not null) GlassesService.ShowPhone(this, (int)result, data);
    }

    private void ShareLog()
    {
        string text = "";
        try
        {
            string[] lines = File.ReadAllLines(Log.FilePath);
            text = LogReport.Clean(string.Join('\n', lines.TakeLast(600)), Build.User ?? "", Build.Host ?? "");
        }
        catch (IOException e) { Log.Warn(e.Message); }
        // Журнал уходит туда, куда выберет сам человек.
        StartActivity(Intent.CreateChooser(new Intent(Intent.ActionSend).SetType("text/plain")!.PutExtra(Intent.ExtraSubject, "Журнал BeastSpace для Android")!.PutExtra(Intent.ExtraText, text), "Куда отправить журнал"));
    }

    // ───────────── Карманный режим ─────────────

    private void EnterPocket()
    {
        if (_pocket is not null) return;
        var cover = new FrameLayout(this) { Clickable = true, Focusable = true };
        cover.SetBackgroundColor(Color.Black);
        var hint = Label("Проведите пальцем снизу доверху, чтобы вернуться", 14, Color.Rgb(0x30, 0x34, 0x3A));
        hint.Gravity = GravityFlags.Center;
        cover.AddView(hint);
        float from = -1;
        cover.Touch += (_, e) =>
        {
            // Карман так не проведёт: нужен один палец от нижней четверти до верхней.
            var t = e.Event!;
            if (t.ActionMasked == MotionEventActions.Down) from = t.GetY();
            else if (t.ActionMasked is MotionEventActions.PointerDown) from = -1;
            else if (t.ActionMasked == MotionEventActions.Up && from > cover.Height * 0.75f && t.GetY() < cover.Height * 0.25f) LeavePocket();
        };
        _root.AddView(_pocket = cover);
        Dim(0.01f, true);
    }

    private void LeavePocket()
    {
        if (_pocket is null) return;
        _root.RemoveView(_pocket);
        _pocket = null;
        Dim(-1, false);
    }

    private void Dim(float brightness, bool full)
    {
        var p = Window!.Attributes!;
        p.ScreenBrightness = brightness;
        Window.Attributes = p;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var c = Window.InsetsController!;
            if (full) c.Hide(WindowInsets.Type.SystemBars()); else c.Show(WindowInsets.Type.SystemBars());
        }
#pragma warning disable CA1422
        else Window.DecorView.SystemUiFlags = full ? SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky : SystemUiFlags.Visible;
#pragma warning restore CA1422
    }

#pragma warning disable CA1422, CS0672 // нужен на версиях до 13, где нового способа ещё нет
    public override void OnBackPressed()
#pragma warning restore CS0672
    {
        if (_pocket is not null) return;
        if (_control is not null) { CloseControl(); return; }
        MoveTaskToBack(true);
    }
#pragma warning restore CA1422
}

/// <summary>Калибровка гироскопа на столе: те же измерения и те же проверки, что в мастере на компьютере.</summary>
internal sealed class GyroDialog(MainActivity activity, Hub? hub) : ICalibrationStage
{
    private readonly CancellationTokenSource _cancel = new();
    private TaskCompletionSource? _press;
    private AlertDialog? _dialog;
    private string _text = "";

    public async void Show()
    {
        if (hub?.Glasses is not { } g) { new AlertDialog.Builder(activity).SetMessage("Сначала подключите очки.")!.SetPositiveButton("Понятно", (_, _) => { })!.Show(); return; }
        _dialog = new AlertDialog.Builder(activity).SetTitle("Гироскоп")!.SetMessage("")!.SetPositiveButton("Подтвердить", (_, _) => { })!.SetNegativeButton("Отмена", (_, _) => _cancel.Cancel())!.SetCancelable(false)!.Create()!;
        _dialog.Show();
        // Обычная кнопка закрыла бы окно, а оно нужно до конца измерения.
        _dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) => { if (_press is null) _dialog.Dismiss(); else _press.TrySetResult(); };
        try
        {
            var r = await new CalibrationFlow(g, this).GyroAsync(_cancel.Token);
            if (r.Good || hub.Config.Glasses.Calibrated.All(x => !x.Good))
            {
                hub.Config.Glasses.Calibrated.RemoveAll(x => x.Step == CalibrationStep.Gyro);
                hub.Config.Glasses.Calibrated.Add(new(CalibrationStep.Gyro, DateTime.Now, r.Good, r.Text));
            }
            hub.SaveGyro();
            hub.Save();
            Log.Info($"Калибровка гироскопа: {(r.Good ? "принято" : "не принято")}. {r.Text}");
            _dialog.SetMessage($"{(r.Good ? "✓ Верно." : "✗ Не принято.")} {r.Text}");
            var ok = _dialog.GetButton((int)DialogButtonType.Positive)!;
            ok.Text = "Готово";
            ok.Visibility = ViewStates.Visible;
        }
        catch (System.OperationCanceledException) { }
        catch (Exception e) { Log.Error("Калибровка", e); _dialog.SetMessage(e.Message); }
    }

    public void Say(string title, string text) { _text = text; _dialog!.SetTitle(title); _dialog.SetMessage(text); }
    public void Progress(string text) => _dialog!.SetMessage(text);
    void ICalibrationStage.Show(PatternKind pattern) { }

    public async Task PressAsync(CancellationToken cancel)
    {
        var press = _press = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await press.Task.WaitAsync(cancel);
        _press = null;
        _dialog!.GetButton((int)DialogButtonType.Positive)!.Visibility = ViewStates.Invisible;
    }
}
