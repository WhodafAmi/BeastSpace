using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;
using BeastSpace.UI;
using Microsoft.Win32;

namespace BeastSpace;

public sealed class MainWindow : Window
{
    private readonly Session _session;
    private readonly ContentControl _page = new();
    private readonly TextBlock _status = Ui.Label("", 13), _stats = Ui.Label("", 12, color: Ui.Muted);
    private readonly Button _start, _preview, _stop, _apply, _update, _take;
    private readonly ListBox _nav = new() { BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent };
    private readonly SpaceMap _map = new() { Height = 300, Margin = new Thickness(0, 0, 0, 12) };
    private readonly DispatcherTimer _second = new() { Interval = TimeSpan.FromSeconds(1) }, _fast = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly (string Title, Func<UIElement> Build)[] _pages;
    private readonly Dictionary<ushort, NumberRow> _glassesRows = [];
    private Hotkeys? _hotkeys;
    private ScreenConfig? _selected;
    private TextBlock? _report, _bridgeStatus;
    private StackPanel? _devices;
    private string _devicesShown = "", _bridgeButtons = "";
    private BridgeDevice? _offered;
    private bool _busy, _closing, _glassesSeen, _saveNeeded;
    private int _fastTicks;
    private UpdateManifest? _newVersion;
    private DateTime _nextUpdateCheck;

    private Workspace Ws => _session.Workspace;

    private readonly bool _shots;

    /// <param name="shots">Окно только для снимков: сеть запускают они сами.</param>
    public MainWindow(Session session, bool shots = false)
    {
        _shots = shots;
        _session = session;
        Title = "BeastSpace — мониторы для VITURE Beast";
        Width = 1180;
        Height = 860;
        MinWidth = 900;
        MinHeight = 600;
        Background = Ui.Back;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _pages = [("Экраны", ScreensPage), ("Изображение", ImagePage), ("Слежение", TrackingPage), ("Очки", GlassesPage), ("Клавиши", HotkeysPage), ("Взгляд", GazePage), ("Мост", BridgePage), ("Система", SystemPage), ("Звук", AudioPage)];

        _start = Ui.Button("▶ В очки", () => Run(() => _session.StartAsync(false)), true);
        _preview = Ui.Button("Предпросмотр", () => Run(() => _session.StartAsync(true)));
        _stop = Ui.Button("■ Стоп", () => Run(_session.StopAsync));
        _apply = Ui.Button("Применить режимы мониторов", () => Run(async () => { _apply!.Visibility = Visibility.Collapsed; await _session.ApplyMonitorsAsync(); }), true);
        _apply.Visibility = Visibility.Collapsed;
        _update = Ui.Button("", () => Run(InstallUpdateAsync), true);
        _update.Visibility = Visibility.Collapsed;
        _take = Ui.Button("", () => { if (_offered is { } d) ConnectTo(d); }, true);
        _take.Visibility = Visibility.Collapsed;
        var buttons = Ui.Wrap(_take, _start, _preview, _stop, Ui.Button("Центр", _session.Recenter), Ui.Button("Отправить логи", SendLogs), _apply, _update);
        var info = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        info.Children.Add(_status);
        info.Children.Add(_stats);
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(buttons);
        header.Children.Add(info);

        foreach (var (title, _) in _pages) _nav.Items.Add(new ListBoxItem { Content = title, Padding = new Thickness(14, 10, 14, 10), FontSize = 14 });
        _nav.SelectionChanged += (_, _) => ShowPage();

        var root = new Grid { Margin = new Thickness(14) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(_nav);
        var right = new DockPanel { Margin = new Thickness(14, 0, 0, 0) };
        DockPanel.SetDock(header, Dock.Top);
        right.Children.Add(header);
        right.Children.Add(new ScrollViewer { Content = _page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 14, 0) });
        Grid.SetColumn(right, 1);
        root.Children.Add(right);
        Content = root;

        _map.SelectionChanged += s => { _selected = s; ShowPage(); };
        _map.Moved += _ => SceneChanged();
        _map.Dropped += _ => { SceneMoved(); ShowPage(); };
        _session.Gaze.FollowRequested += () => SetFollow(Ws.Follow == FollowMode.HeadLocked ? FollowMode.Anchored : FollowMode.HeadLocked);
        _session.Gaze.Hint += text => { if (_session.Engine is { } e) e.ShowHint(HintImage.Draw(text), 3.5); };
        _session.Gaze.Placed += s => { _selected = s; SceneMoved(); if (_nav.SelectedIndex == 0) ShowPage(); };
        _session.Changed += () => Dispatcher.BeginInvoke(Refresh);
        _session.SettingsChanged += () => _saveNeeded = true;
        _session.Confirm = (request, cancel) => Dispatcher.InvokeAsync(() => PairWindow.AskAsync(this, request, cancel)).Task.Unwrap();
        _session.GlassesReported += (id, value) => Dispatcher.BeginInvoke(() => { if (_glassesRows.TryGetValue(id, out var row)) row.Show(value); });
        _second.Tick += async (_, _) => { if (_busy) return; await _session.TickAsync(); Refresh(); if (_saveNeeded) Save(); if (_session.Config.CheckUpdates && DateTime.UtcNow > _nextUpdateCheck) await CheckUpdatesAsync(); };
        _fast.Tick += (_, _) => FastTick();
        _nav.SelectedIndex = 0;
        Refresh();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hotkeys = new Hotkeys(new WindowInteropHelper(this).Handle, OnHotkey);
        RegisterHotkeys();
        _second.Start();
        _fast.Start();
        if (!_shots) StartNetwork();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _second.Stop();
        _fast.Stop();
        _hotkeys?.Dispose();
        IsEnabled = false;
        _status.Text = "Завершаю работу…";
        // Close() нельзя звать, пока обрабатывается это же событие.
        await Dispatcher.Yield(DispatcherPriority.Background);
        try { Save(); await _session.StopAsync(); }
        catch (Exception ex) { Log.Error("Закрытие", ex); }
        Close();
    }

    private void ShowPage()
    {
        _glassesRows.Clear();
        _report = _bridgeStatus = null;
        _devices = null;
        if (_map.Parent is Panel p) p.Children.Remove(_map);
        if (_nav.SelectedIndex >= 0) _page.Content = _pages[_nav.SelectedIndex].Build();
    }

    /// <summary>Снимки всех страниц для проверки вёрстки (ключ --shots). Настройки при этом не сохраняются.</summary>
    public async Task SaveShotsAsync(string folder)
    {
        _second.Stop();
        _closing = true;
        Directory.CreateDirectory(folder);
        // Список компьютеров наполняется сам, если рядом запущена проверка --check-host.
        await _session.StartNetworkAsync();
        await Task.Delay(3500);
        for (int i = 0; i < _pages.Length; i++)
        {
            _nav.SelectedIndex = i;
            await Task.Delay(300);
            Shot(this, $"{i + 1}.png");
        }
        var pair = PairWindow.ShowWaiting(this, "Ноутбук", "123 456", () => { });
        await Task.Delay(300);
        Shot(pair, "pair.png");
        pair.Close();
        var wizard = new CalibrationWindow(_session) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000 };
        wizard.Show();
        await Task.Delay(300);
        // Мастер целиком: поддельные очки, настоящий рендер за краем стола, кнопки нажимаются как рукой.
        using (var glasses = new Diagnostics.FakeGlasses(true))
        using (var engine = new RenderEngine(new DisplayInfo("CHECK", "", "", -30000, 100, 1920, 1080, 120, false, false, 1), new Scene(Ws, [], false), () => glasses.Pose))
        {
            _session.Attach(glasses, engine);
            wizard.Begin(CalibrationStep.Level);
            await Task.Delay(500);
            Shot(wizard, "calibration.png");
            Diagnostics.SavePng(await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5)), Path.Combine(folder, "calibration-glasses.png"));
            for (int i = 0; i < 12 && wizard.Result.Length == 0; i++) { wizard.Confirm(); await Task.Delay(700); }
            Shot(wizard, "calibration-done.png");
            await File.WriteAllTextAsync(Path.Combine(folder, "calibration.txt"), wizard.Result);
            // Мастер сам включил 3D — сам и возвращает прежний режим.
            (_session.Config.Glasses.FlatMode, _session.Config.Glasses.VideoMode, wizard.OwnStereo) = (0x33, 0x37, true);
            wizard.Close();
            for (int i = 0; i < 40 && _session.Config.Glasses.VideoMode != 0x33; i++) await Task.Delay(100);
            await File.AppendAllTextAsync(Path.Combine(folder, "calibration.txt"), $"\nПосле мастера: 0x{_session.Config.Glasses.VideoMode:X2}, должно быть 0x33");
            await Task.Delay(300);
            // Возврат в 2D закрыл прежний вывод.
            using var again = new RenderEngine(engine.Target, new Scene(Ws, [], false), () => glasses.Pose);
            _session.Attach(glasses, again);
            await File.WriteAllTextAsync(Path.Combine(folder, "places.txt"), await CheckPlacesAsync());
            _nav.SelectedIndex = 0;
            ShowPage();
            await Task.Delay(300);
            Shot(this, "places.png");
        }
        _session.Dispose();

        void Shot(Window window, string name)
        {
            var root = (FrameworkElement)window.Content;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Ui.Back, null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
                dc.DrawRectangle(new System.Windows.Media.VisualBrush(root) { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left, AlignmentY = System.Windows.Media.AlignmentY.Top }, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            bitmap.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name));
            encoder.Save(file);
        }
    }

    /// <summary>Экран не должен оставаться «в руке»: ни после остановки, ни после центра, ни если о нём забыли. Нажатия поддельные, настройки не сохраняются.</summary>
    private async Task<string> CheckPlacesAsync()
    {
        var t = new System.Text.StringBuilder();
        void Check(bool good, string text) => t.AppendLine($"{(good ? "верно " : "ОШИБКА")} {text}");
        var gaze = _session.Gaze;
        Ws.Follow = FollowMode.Anchored;
        var settings = _session.Config.Gaze;
        bool old = settings.Buttons;
        foreach (bool enabled in new[] { false, true })
        {
            settings.Buttons = enabled;
            gaze.OnReport(VitureProtocol.ReportDof, 1);
            gaze.OnReport(VitureProtocol.ReportBrightness, 6);
            gaze.OnReport(VitureProtocol.ReportDof, 2);
            gaze.OnReport(VitureProtocol.ReportDof, 0);
            await Task.Delay(420);
            Check(Ws.Follow == (enabled ? FollowMode.Anchored : FollowMode.HeadLocked), $"R1 переключает привязку один раз, кнопки {enabled}");
            Check(gaze.Mode == GazeMode.Off, $"R1 не включает курсор, кнопки {enabled}");
        }
        settings.Buttons = false;
        gaze.Toggle(GazeMode.Cursor);
        gaze.OnReport(VitureProtocol.ReportDof, 1);
        await Task.Delay(150);
        Ws.Follow = FollowMode.Anchored;
        Check(gaze.Mode == GazeMode.Cursor, "R1 не переключает курсор в расстановку");
        gaze.Toggle(GazeMode.Cursor);
        Check(gaze.Mode == GazeMode.Off, "повторное сочетание выключает курсор");
        settings.Buttons = old;
        var s = new ScreenConfig { Name = "Проверочный", Source = ScreenSource.Window, Yaw = 150, Pitch = 3 };
        Ws.Screens.Add(s);
        async Task Look(double yaw, double pitch) { gaze.OnGaze(new GazePoint(s.Id, default, null, yaw, pitch)); await Task.Delay(200); }
        async Task Take() { await Look(150, 3); gaze.Toggle(GazeMode.Move); gaze.ToggleGrab(); await Look(150, 3); }

        await Take();
        await Look(120, 10);
        Check(gaze.Grabbing && s.Yaw == 120, $"взятый экран идёт за головой: {s.Yaw}");
        settings.Buttons = false;
        gaze.OnReport(VitureProtocol.ReportRecenter, 0);
        await Look(0, 0);
        settings.Buttons = old;
        Check(!gaze.Grabbing && Math.Abs(s.Yaw) > 90, $"центр отпускает экран, и он не прыгает: {s.Yaw}");
        gaze.Stop();

        (s.Yaw, s.Pitch) = (150, 3);
        await Take();
        gaze.Stop();
        await Look(20, 0);
        Check(!gaze.Grabbing && s.Yaw > 90 && gaze.Mode == GazeMode.Off, $"остановка отпускает экран: {s.Yaw}");
        gaze.ToggleGrab();
        await Look(30, 0);
        Check(!gaze.Grabbing, "вне режима расстановки экран не берётся");

        (s.Yaw, s.Pitch) = (150, 3);
        double hold = gaze.HoldSeconds;
        gaze.HoldSeconds = 1;
        await Take();
        gaze.NextAction();
        await Task.Delay(100);
        await Look(100, -10);
        Check(s.TiltY != 0, $"в действии «наклон» экран крутится: {s.TiltY}");
        await Task.Delay(1500);
        gaze.HoldSeconds = hold;
        Check(!gaze.Grabbing && gaze.Mode == GazeMode.Off && (s.Yaw, s.Pitch, s.TiltX, s.TiltY) == (150, 3, 0, 0), $"забытый экран вернулся сам: {s.Yaw}/{s.Pitch}, наклон {s.TiltX}/{s.TiltY}");

        (s.HeadLocked, s.TiltY, Ws.Follow) = (true, 40, FollowMode.SmoothFollow);
        Check(WhyNotInPlace() is not null, "окно объясняет, почему экраны ходят за головой");
        _placesBefore = (Ws, _session.RestorePlaces());
        Check(Ws.Follow == FollowMode.Anchored && Ws.Screens.All(x => !x.Enabled || x is { HeadLocked: false, TiltX: 0, TiltY: 0, Roll: 0 }) && WhyNotInPlace() is null, "все экраны снова на местах");
        UndoPlaces();
        Check(s.HeadLocked && s.TiltY == 40 && Ws.Follow == FollowMode.SmoothFollow, "отмена вернула прежнюю расстановку");
        _placesBefore = (Ws, _session.RestorePlaces());
        Ws.Screens.Remove(s);

        // Громкость с очков Windows не достаётся, с настоящей клавиатуры — возвращается ей. Сама громкость при проверке не меняется.
        foreach (bool own in new[] { true, false })
        {
            var pressed = new List<bool>();
            var replayed = new List<byte>();
            using var keys = new VolumeKeys(() => own ? System.Diagnostics.Stopwatch.GetTimestamp() : 0, up => { lock (pressed) pressed.Add(up); }, key => { lock (replayed) replayed.Add(key); });
            VolumeKeys.Press(0xAF, VolumeKeys.TestMark);
            VolumeKeys.Press(0xAE, VolumeKeys.TestMark);
            await Task.Delay(300);
            Check(own ? replayed.Count == 0 && pressed is [true, false] or [false, true] : pressed.Count == 0 && replayed.Count == 2, $"клавиши громкости {(own ? "очков стали нажатиями" : "клавиатуры вернулись в Windows")}: {pressed.Count} и {replayed.Count}");
        }

        await _session.Glasses!.SetAsync(VitureProtocol.SetDof, 1);
        await _session.TickAsync();
        for (int i = 0; i < 20 && await _session.Glasses.GetAsync(VitureProtocol.GetDof) != 0; i++) await Task.Delay(100);
        Check(await _session.Glasses.GetAsync(VitureProtocol.GetDof) == 0, "встроенный 3DoF очков выключается сам");
        return t.ToString();
    }

    /// <summary>Тихая проверка раз в шесть часов: без сети программа работает как обычно.</summary>
    private async Task CheckUpdatesAsync()
    {
        _nextUpdateCheck = DateTime.UtcNow.AddHours(6);
        try { ShowUpdate(await Updater.CheckAsync()); }
        catch (InvalidOperationException e) { Log.Warn(e.Message); }
    }

    private void ShowUpdate(UpdateManifest? update)
    {
        _newVersion = update;
        _update.Content = $"Обновить до {update?.Version}";
        _update.Visibility = update is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task InstallUpdateAsync()
    {
        if (_newVersion is not { } update) return;
        _update.IsEnabled = false;
        try
        {
            await Updater.InstallAsync(update, percent => Dispatcher.BeginInvoke(() => _update.Content = $"Скачиваю {percent}%"));
            Updater.Restart();
        }
        catch { ShowUpdate(update); throw; }
        finally { _update.IsEnabled = true; }
        Close();
    }

    private void SendLogs()
    {
        var c = _session.Config;
        if (!c.LogsArePublicAccepted)
        {
            if (MessageBox.Show(this, "Откроется страница GitHub с готовым отчётом: войдите в свой аккаунт и нажмите Create.\n\nОтчёт виден всем. Имя пользователя, код моста, почта и внешние адреса из него убираются, остаются сведения о видеокарте, дисплеях и ошибках.\n\nПродолжить?",
                Title, MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
            c.LogsArePublicAccepted = true;
            _saveNeeded = true;
        }
        Run(async () =>
        {
            var sender = await Task.Run(() => new LogSender(Diagnostics.Report(_session), LogSender.ReadLog()));
            string opened;
            try { opened = await Task.Run(sender.Open); }
            catch (InvalidOperationException e) { opened = e.Message; }
            new SendLogWindow(sender, opened) { Owner = this }.Show();
        });
    }

    /// <summary>Ключ --start: то же, что кнопка «В очки», как только компьютер с очками найден.</summary>
    public async void StartWhenReady()
    {
        for (int i = 0; i < 40 && (_busy || !_session.ReadyToStart); i++) await Task.Delay(500);
        Run(() => _session.StartAsync(false));
    }

    private async void Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Refresh();
        try { Save(); await action(); }
        catch (Exception e)
        {
            Log.Error("Действие", e);
            MessageBox.Show(this, e.Message, "BeastSpace", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy = false; Refresh(); }
    }

    private void Save() { _saveNeeded = false; _session.SaveConfig(); }
    private void SceneChanged() { _saveNeeded = true; _session.UpdateScene(); _map.InvalidateVisual(); }
    /// <summary>Экраны встали на новые места: рабочий стол Windows повторит их порядок.</summary>
    private void SceneMoved() { SceneChanged(); _session.RequestArrange(); }

    private void ModesChanged()
    {
        _saveNeeded = true;
        _map.InvalidateVisual();
        if (_session.Active) _apply.Visibility = Visibility.Visible;
    }

    private void Refresh()
    {
        _status.Text = _session.Status;
        _start.IsEnabled = _preview.IsEnabled = !_busy;
        _stop.IsEnabled = !_busy && _session.Active;
        if (!_session.Active) _apply.Visibility = Visibility.Collapsed;
        bool glasses = _session.Glasses is not null;
        if (glasses != _glassesSeen) { _glassesSeen = glasses; if (_nav.SelectedIndex == 3) ShowPage(); }
        if (_audioStatus is not null) _audioStatus.Text = _session.AudioStatus;
        // Кто-то взял или вернул очки, появилась помеха: на странице другие кнопки.
        if (_bridgeStatus is not null && BridgeButtons() != _bridgeButtons) ShowPage();
        if (_bridgeStatus is not null) _bridgeStatus.Text = BridgeStatus();
        RefreshDevices();
        if (_report is not null) _report.Text = Diagnostics.Report(_session);
    }

    private void FastTick()
    {
        // Пока экран несут взглядом, он обновляется почти с частотой кадра.
        _fast.Interval = TimeSpan.FromMilliseconds(_session.Gaze.Grabbing ? 12 : 50);
        _session.Gaze.TickGrab();
        _session.TickCursor();
        if (++_fastTicks % (_session.Gaze.Grabbing ? 8 : 2) != 0) return;
        var stats = _session.Engine?.Stats;
        string sensors = _session.Glasses is { } g ? $"Beast: датчики {g.ImuRate:F0} Гц{(g.BiasReady ? "" : ", экраны могут уплывать — положите очки на стол на 5 секунд")}" : _session.Config.Bridge.UseRemote ? _session.Bridge is null ? "Мост: нет связи с компьютером очков" : "Мост: очки к тому компьютеру не подключены" : "Очки по USB не найдены";
        _stats.Text = stats is null ? sensors : $"{sensors} · {stats.Width}×{stats.Height}{(stats.Stereo ? " 3D" : "")} · {stats.Fps:F0} кадр/с · {stats.CpuMs:F1} мс{(stats.LinkMs > 0 ? $" · мост {stats.LinkMs:F0} мс" : "")}{_session.Gaze.Mode switch { GazeMode.Cursor => " · курсор ведёт взгляд", GazeMode.Move => " · расстановка взглядом", _ => "" }}";
        _map.Gaze = stats is null ? null : (stats.YawDeg, stats.PitchDeg);
        if (_map.Parent is not null) _map.InvalidateVisual();
    }

    private void RegisterHotkeys()
    {
        var failed = _hotkeys!.Register(_session.Config.Hotkeys);
        if (failed.Count > 0) Log.Warn($"Сочетания заняты: {string.Join(", ", failed)}.");
    }

    private async void OnHotkey(HotkeyAction action)
    {
        try
        {
            switch (action)
            {
                case HotkeyAction.Recenter: _session.Recenter(); break;
                case HotkeyAction.ToggleOutput: if (_session.Engine is { } e) e.Hidden = !e.Hidden; break;
                case HotkeyAction.CycleFollow: SetFollow((FollowMode)(((int)Ws.Follow + 1) % 3)); break;
                case HotkeyAction.CursorToGaze: _session.CursorToGaze(); break;
                case HotkeyAction.FocusScreenHere: if (_session.BringCursorScreenHere() is not null) { _saveNeeded = true; if (_nav.SelectedIndex == 0) ShowPage(); } break;
                case HotkeyAction.GazeCursor: _session.Gaze.Toggle(GazeMode.Cursor); break;
                case HotkeyAction.GazeMove: _session.Gaze.Toggle(GazeMode.Move); break;
                case HotkeyAction.GazeLeft: if (_session.Gaze.Mode == GazeMode.Move) _session.Gaze.ToggleGrab(); else _session.Gaze.Click(false); break;
                case HotkeyAction.GazeRight: if (_session.Gaze.Mode == GazeMode.Move) _session.Gaze.NextAction(); else _session.Gaze.Click(true); break;
                case HotkeyAction.GazeHold: _session.Gaze.ToggleHold(); break;
                case HotkeyAction.GazeTouch: _session.Gaze.ToggleTouch(); break;
                case HotkeyAction.ScreensCloser: StepScreens(1 / 1.1); break;
                case HotkeyAction.ScreensFarther: StepScreens(1.1); break;
                case HotkeyAction.NextPreset: SetPreset((LoadPreset)(((int?)Ws.Preset + 1 ?? 0) % PresetNames.Length)); if (_nav.SelectedIndex == 0) ShowPage(); break;
                case HotkeyAction.Content3D: NextContent(); break;
                case HotkeyAction.NextBackground: NextBackground(); break;
                case HotkeyAction.ZoomIn: Ws.Zoom = Math.Min(400, Ws.Zoom * 1.1); SceneChanged(); break;
                case HotkeyAction.ZoomOut: Ws.Zoom = Math.Max(25, Ws.Zoom / 1.1); SceneChanged(); break;
                case HotkeyAction.BrightnessUp: await Step(VitureProtocol.GetBrightness, VitureProtocol.SetBrightness, VitureProtocol.ReportBrightness, 1, VitureProtocol.MaxBrightness); break;
                case HotkeyAction.BrightnessDown: await Step(VitureProtocol.GetBrightness, VitureProtocol.SetBrightness, VitureProtocol.ReportBrightness, -1, VitureProtocol.MaxBrightness); break;
                case HotkeyAction.FilmDarker: await Step(VitureProtocol.GetFilm, VitureProtocol.SetFilm, VitureProtocol.ReportFilm, 1, VitureProtocol.MaxFilm); break;
                case HotkeyAction.FilmLighter: await Step(VitureProtocol.GetFilm, VitureProtocol.SetFilm, VitureProtocol.ReportFilm, -1, VitureProtocol.MaxFilm); break;
                case HotkeyAction.NextWorkspace:
                    int i = _session.Config.Workspaces.IndexOf(Ws);
                    SelectWorkspace(_session.Config.Workspaces[(i + 1) % _session.Config.Workspaces.Count].Name);
                    if (_session.Active) Run(_session.ApplyMonitorsAsync);
                    break;
            }
        }
        catch (Exception ex) { Log.Error($"Клавиша {action}", ex); }
    }

    private async Task Step(ushort get, ushort set, ushort report, int delta, int max)
    {
        if (_session.Glasses is not { } g || await g.GetAsync(get) is var now && now < 0) return;
        int next = Math.Clamp(now + delta, 0, max);
        if (next != now && await SendLevel(g, set, next) && _glassesRows.TryGetValue(report, out var row)) row.Show(next);
    }

    /// <summary>Яркость и громкость очки ждут двумя байтами, затемнение — одним.</summary>
    private static Task<bool> SendLevel(GlassesLink g, ushort id, int value) =>
        id is VitureProtocol.SetBrightness or VitureProtocol.SetVolume ? g.SetAsync(id, (byte)value, 0) : g.SetAsync(id, (byte)value);

    // ───────────── Экраны ─────────────

    private UIElement ScreensPage()
    {
        if (_selected is null || !Ws.Screens.Contains(_selected)) _selected = Ws.Screens.FirstOrDefault();
        _map.Screens = Ws.Screens;
        _map.Selected = _selected;
        _map.Surface = Ws.Surface;
        _map.FovHorizontal = Math.Atan(ScreenGeometry.TanHalfHorizontal(Ws.FovDiagonal)) * 360 / Math.PI;
        var config = _session.Config;
        var workspaces = Ui.Combo(config.Workspaces.Select(w => (w.Name, w.Name)), Ws.Name, SelectWorkspace);
        workspaces.MinWidth = 190;
        workspaces.Margin = new Thickness(0, 0, 8, 0);
        var layouts = Ui.Combo(Layouts.All, "", id =>
        {
            Ws.Screens = NewScreens(id, Ws.Screens.FirstOrDefault(s => s.Source == ScreenSource.Virtual)?.Hz ?? 60);
            _selected = Ws.Screens[0];
            ModesChanged();
            Dispatcher.BeginInvoke(ShowPage);
        });
        layouts.MinWidth = 210;
        layouts.Margin = new Thickness(0, 0, 8, 0);

        var page = new StackPanel();
        page.Children.Add(Ui.Section("Рабочее пространство", Ui.Wrap(workspaces,
            Ui.Button("Новое", () => AddWorkspace(new Workspace { Name = "Пространство", Screens = NewScreens("one", 60) })),
            Ui.Button("Копия", () => { var w = Ws.Clone(); w.Name += " — копия"; AddWorkspace(w); }),
            Ui.Button("Экспорт…", ExportWorkspace), Ui.Button("Импорт…", ImportWorkspace),
            Ui.Button("Удалить", DeleteWorkspace)),
            Ui.Row("Название", Ui.Input(Ws.Name, RenameWorkspace)),
            Ui.Row("Готовая раскладка", layouts),
            Ui.Row("Поверхность", Ui.Combo([(SpaceSurface.Cylinder, "Ровная стена — ряды стоят друг над другом"), (SpaceSurface.Sphere, "Сфера — каждый экран повёрнут к глазам")], Ws.Surface, v => { Ws.Surface = v; SpaceLayout.Tidy(Ws.Screens, v); SceneMoved(); Dispatcher.BeginInvoke(ShowPage); })),
            Ui.Row("Нагрузка", Ui.Combo(PresetNames.Select((n, i) => (i, n)).Prepend((-1, "Своя (настроено вручную)")), Ws.Preset is { } now ? (int)now : -1, v => { if (v >= 0) SetPreset((LoadPreset)v); })),
            Ui.Row("Экраны без взгляда", Ui.Combo([(0, "Обновлять каждый кадр"), (30, "30 раз в секунду"), (15, "15 раз в секунду"), (10, "10 раз в секунду"), (5, "5 раз в секунду")], Ws.UnfocusedFps, v => { Ws.UnfocusedFps = v; SceneChanged(); Dispatcher.BeginInvoke(ShowPage); })),
            new NumberRow("Все экраны: расстояние", SpaceLayout.MinDistance, 8, 0.05, SpaceLayout.MeanDistance(Ws.Screens), "м", v => ScaleScreens(v / SpaceLayout.MeanDistance(Ws.Screens))),
            Ui.Row("Чёткость текста", Ui.Combo([(0d, $"Авто — по видеокарте и расстоянию{(_session is { Active: true } && Ws.Density == 0 ? $" (не выше ×{_session.Density:0.#})" : "")}"), (1d, "Обычная ×1 — для слабой видеокарты"), (1.5, "Высокая, до ×1,5"), (2d, "Максимальная, до ×2 — без лесенки на буквах")], Ws.Density, SetDensity)),
            Ui.Check("Показывать и настоящие экраны этого компьютера", config.ShowHostScreens, ShowHost)));
        page.Children.Add(_map);
        if (WhyNotInPlace() is { } why) page.Children.Add(Ui.Label(why, 13, color: Ui.Warn));
        page.Children.Add(Ui.Wrap([
            Ui.Button("Вернуть экраны на места", () => { _placesBefore = (Ws, _session.RestorePlaces()); SceneChanged(); ShowPage(); }),
            Ui.Button("Расставить ровно", () => { SpaceLayout.Tidy(Ws.Screens, Ws.Surface); SceneMoved(); ShowPage(); }, true),
            Ui.Button("Сделать все чёткими", MakeSharp),
            Ui.Button("Крупнее буквы, экраны на месте", EnlargeText),
            .. _placesBefore is { } b && b.Space == Ws ? new UIElement[] { Ui.Button("Вернуть, как было", UndoPlaces) } : [],
            Ui.Label("Перетаскивайте экраны мышью: они прилипают краями. Alt — ставить свободно.", 12, color: Ui.Muted)]));
        page.Children.Add(Ui.Wrap(
            Ui.Button("+ Монитор", () => AddScreen(new ScreenConfig { Source = ScreenSource.Virtual })),
            Ui.Button("+ Физический экран", () => AddScreen(new ScreenConfig { Source = ScreenSource.Physical, Name = "Экран ПК", SourceName = UnusedHost() })),
            Ui.Button("+ Окно программы", () => AddScreen(new ScreenConfig { Source = ScreenSource.Window, Name = "Окно" })),
            Ui.Button("Дублировать", () => { if (_selected is { } s) AddScreen(s.Clone(true)); }),
            Ui.Button("Удалить экран", () => { if (_selected is { } s) { Ws.Screens.Remove(s); _selected = null; ModesChanged(); _session.UpdateScene(); _session.RequestArrange(); ShowPage(); } })));
        if (_selected is { } screen) page.Children.Add(ScreenEditor(screen));
        return page;
    }

    private (Workspace Space, (List<ScreenConfig> Screens, FollowMode Follow) Was)? _placesBefore;

    private void UndoPlaces()
    {
        if (_placesBefore is not { } b || b.Space != Ws) return;
        _placesBefore = null;
        // Экраны, удалённые после, не возвращаются, а добавленные остаются.
        foreach (var was in b.Was.Screens)
            if (Ws.Screens.FirstOrDefault(s => s.Id == was.Id) is { } s)
                (s.Yaw, s.Pitch, s.Roll, s.TiltX, s.TiltY, s.Distance, s.DiagonalInches, s.HeadLocked) = (was.Yaw, was.Pitch, was.Roll, was.TiltX, was.TiltY, was.Distance, was.DiagonalInches, was.HeadLocked);
        Ws.Follow = b.Was.Follow;
        SceneMoved();
        ShowPage();
    }

    /// <summary>Почему экран ходит за головой: обычно это настройка, о которой забыли.</summary>
    private string? WhyNotInPlace()
    {
        var locked = Ws.Screens.Where(s => s is { Enabled: true, HeadLocked: true }).Select(s => s.Name).ToList();
        if (Ws.Follow != FollowMode.Anchored) return "Экраны следуют за головой: так выбрано на странице «Слежение» или клавишей. «Вернуть экраны на места» закрепит их.";
        return locked.Count > 0 ? $"Всегда перед глазами: {string.Join(", ", locked)}. «Вернуть экраны на места» поставит {(locked.Count == 1 ? "его" : "их")} в пространство." : null;
    }

    private UIElement ScreenEditor(ScreenConfig s)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var source = new List<UIElement>
        {
            Ui.Row("Название", Ui.Input(s.Name, t => { if (t.Trim().Length > 0) s.Name = t.Trim(); SceneChanged(); })),
            Ui.Row("Источник", Ui.Combo([(ScreenSource.Virtual, "Виртуальный монитор"), (ScreenSource.Physical, "Физический экран ПК"), (ScreenSource.Window, "Окно программы")], s.Source,
                v => { s.Source = v; s.SourceName = ""; ModesChanged(); Dispatcher.BeginInvoke(ShowPage); })),
            Ui.Check("Включён", s.Enabled, v => { s.Enabled = v; ModesChanged(); _session.UpdateScene(); }),
            Ui.Row("Картинка на экране", Ui.Combo(Enum.GetValues<ScreenContent>().Select(c => (c, StereoContent.Name(c))), s.Content, v => { SetContent(s, v); Dispatcher.BeginInvoke(ShowPage); })),
        };
        if (s.Content != ScreenContent.Flat)
        {
            source.Add(Ui.Check("Поменять левый и правый кадр местами", s.SwapEyes, v => { s.SwapEyes = v; SceneChanged(); }));
            source.Add(_session.IsStereoOn ? Ui.Label("3D в очках включено: каждый глаз видит свой кадр.", 12, color: Ui.Muted)
                : Ui.Wrap(Ui.Button("Включить 3D в очках", () => SetStereo(true), true), Ui.Label("Пока 3D выключено, оба глаза видят левый кадр.", 12, color: Ui.Muted)));
        }
        if (s.Source == ScreenSource.Virtual)
        {
            var presets = new (string, string)[] { ("1920×1080", "Full HD 16:9"), ("1920×1200", "WUXGA 16:10 (родное для Beast)"), ("2560×1440", "QHD 16:9"), ("2560×1600", "16:10"), ("3440×1440", "UltraWide 21:9"), ("3840×1080", "Super Ultrawide 32:9"), ("5120×1440", "32:9"), ("3840×2160", "4K"), ("1080×1920", "вертикальный Full HD"), ("1440×2560", "вертикальный QHD") };
            source.Add(Ui.Row("Готовое разрешение", Ui.Combo(presets.Select(p => (p.Item1, $"{p.Item1} — {p.Item2}")), $"{s.Width}×{s.Height}", v =>
            {
                var wh = v.Split('×');
                (s.Width, s.Height) = (int.Parse(wh[0]), int.Parse(wh[1]));
                Fit(s);
                ModesChanged();
                Dispatcher.BeginInvoke(ShowPage);
            })));
            source.Add(new NumberRow("Ширина", 640, 7680, 2, s.Width, "пкс", v => { s.Width = (int)v; ModesChanged(); }));
            source.Add(new NumberRow("Высота", 480, 4320, 2, s.Height, "пкс", v => { s.Height = (int)v; ModesChanged(); }));
            source.Add(new NumberRow("Частота", 24, 240, 1, s.Hz, "Гц", v => { s.Hz = (int)v; ModesChanged(); }));
            source.Add(Ui.Row("Масштаб Windows", Ui.Combo(new[] { 100, 125, 150, 175, 200, 225, 250, 300 }.Select(p => (p, $"{p}%")), s.ScalePercent, v => { s.ScalePercent = v; Fit(s); ModesChanged(); Dispatcher.BeginInvoke(ShowPage); })));
        }
        else if (s.Source == ScreenSource.Physical)
            source.Add(Ui.Row("Экран", Ui.Combo(Session.Displays().Where(d => !d.IsVirtual).Select(d => (d.DeviceName, d.Title)).Prepend(("", "Основной экран компьютера")), s.SourceName, v => { s.SourceName = v; SceneChanged(); })));
        else
        {
            source.Add(Ui.Row("Окно", Ui.Combo(WindowList.GetAll().Select(w => (w.Title, w.Title)), s.SourceName, v => { s.SourceName = v; SceneChanged(); Dispatcher.BeginInvoke(ShowPage); })));
            source.Add(Ui.Row("Или часть заголовка", Ui.Input(s.SourceName, v => { s.SourceName = v; SceneChanged(); })));
        }
        panel.Children.Add(Ui.Section(s.Name, [.. source]));

        NumberRow? diagonal = null, angular = null;
        var sharpness = Ui.Label(SharpnessOf(s), 12, color: Ui.Muted);
        void SizeChanged() { diagonal!.Show(s.DiagonalInches); angular!.Show(s.AngularWidth); sharpness.Text = SharpnessOf(s); SceneChanged(); }
        diagonal = new NumberRow("Диагональ", 5, 300, 0.5, s.DiagonalInches, "″", v => { s.DiagonalInches = v; SizeChanged(); });
        angular = new NumberRow("Ширина в поле зрения", 5, 150, 0.5, s.AngularWidth, "°", v => { s.SetAngularWidth(v); SizeChanged(); });
        panel.Children.Add(Ui.Section("Положение и форма",
            Ui.Wrap(Ui.Button("Чёткий размер", () => { Fit(s); SceneMoved(); ShowPage(); }, true), sharpness),
            new NumberRow("Влево / вправо", -180, 180, 0.1, s.Yaw, "°", v => { s.Yaw = v; SceneChanged(); }),
            new NumberRow("Вниз / вверх", -85, 85, 0.1, s.Pitch, "°", v => { s.Pitch = v; SceneChanged(); }),
            new NumberRow("Расстояние", 0.3, 20, 0.05, s.Distance, "м", v => { s.Distance = v; SizeChanged(); }),
            diagonal, angular,
            new NumberRow("Изогнутость", 0, 100, 1, s.Curvature, "%", v => { s.Curvature = v; SceneChanged(); }),
            new NumberRow("Поворот панели", -180, 180, 0.5, s.Roll, "°", v => { s.Roll = v; SceneChanged(); }),
            new NumberRow("Наклон вперёд / назад", -80, 80, 0.5, s.TiltX, "°", v => { s.TiltX = v; SceneChanged(); }),
            new NumberRow("Разворот вбок", -80, 80, 0.5, s.TiltY, "°", v => { s.TiltY = v; SceneChanged(); }),
            new NumberRow("Непрозрачность", 5, 100, 1, s.Opacity, "%", v => { s.Opacity = v; SceneChanged(); }),
            Ui.Check("Закрепить перед глазами (не остаётся в пространстве)", s.HeadLocked, v => { s.HeadLocked = v; SceneChanged(); })));
        return panel;
    }

    /// <summary>Меняет формат картинки. Сжатие влияет на форму экрана, поэтому место проверяется заново.</summary>
    private void SetContent(ScreenConfig s, ScreenContent content)
    {
        bool wide = s.Content == ScreenContent.WideSideBySide != (content == ScreenContent.WideSideBySide);
        s.Content = content;
        if (wide) { Fit(s); SceneMoved(); } else SceneChanged();
    }

    private void SetStereo(bool on) => Run(async () => { try { await _session.SetStereoAsync(on); } finally { ShowPage(); } });

    /// <summary>Клавиша: формат 3D у экрана под взглядом, а без взгляда — у выбранного.</summary>
    private void NextContent()
    {
        var s = Ws.Screens.FirstOrDefault(x => x.Id == _session.Engine?.Stats?.GazeScreenId) ?? _selected;
        if (s is null) return;
        SetContent(s, StereoContent.Next(s.Content));
        _session.Engine?.ShowHint(HintImage.Draw($"{StereoContent.Name(s.Content)}{(s.Content != ScreenContent.Flat && !_session.IsStereoOn ? "\nВ очках сейчас 2D: 3D включается на странице «Экраны»" : "")}"), 2.5);
        if (_nav.SelectedIndex == 0) ShowPage();
    }

    private static readonly (SpaceBackground Kind, string Title)[] Backgrounds =
    [
        (SpaceBackground.None, "Нет — видно комнату сквозь линзы"), (SpaceBackground.Stars, "Звёздное небо"), (SpaceBackground.Sunset, "Закат над морем"),
        (SpaceBackground.Mountains, "Горы"), (SpaceBackground.Grid, "Тёмная комната с сеткой"), (SpaceBackground.Photo, "Своя панорама 360°"),
    ];

    private void NextBackground()
    {
        int count = Ws.BackgroundImage.Length > 0 ? Backgrounds.Length : Backgrounds.Length - 1;
        Ws.Background = (SpaceBackground)(((int)Ws.Background + 1) % count);
        SceneChanged();
        _session.Engine?.ShowHint(HintImage.Draw($"Фон: {Backgrounds.First(b => b.Kind == Ws.Background).Title}"), 1.5);
        if (_nav.SelectedIndex == 1) ShowPage();
    }

    private void ChoosePanorama()
    {
        var dialog = new OpenFileDialog { Title = "Панорама 360° (ширина вдвое больше высоты)", Filter = "Картинки|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.webp" };
        if (dialog.ShowDialog(this) != true) return;
        (Ws.BackgroundImage, Ws.Background) = (dialog.FileName, SpaceBackground.Photo);
        SceneChanged();
        ShowPage();
    }

    private void Calibrate() => OpenCalibration(null);

    private void OpenCalibration(CalibrationStep? step)
    {
        new CalibrationWindow(_session, step) { Owner = this }.ShowDialog();
        _saveNeeded = true;
        ShowPage();
    }

    private void AddScreen(ScreenConfig s)
    {
        if (s.Source == ScreenSource.Virtual && Ws.VirtualScreens.Count() >= VddSettings.MaxMonitors)
        {
            MessageBox.Show(this, $"Поддерживается до {VddSettings.MaxMonitors} виртуальных мониторов.", Title);
            return;
        }
        if (s.Source == ScreenSource.Physical && Session.Displays().FirstOrDefault(d => s.SourceName.Length > 0 ? d.DeviceName == s.SourceName : d.Primary) is { } host)
            (s.Width, s.Height, s.ScalePercent) = (host.Width, host.Height, DisplayManager.GetScale(host.DeviceName));
        s.SetPixelPerfect(Ws.FovDiagonal);
        // Новый экран продолжает средний ряд вправо, потом влево, а когда по бокам далеко — встаёт сверху.
        var row = Ws.Screens.Where(x => x is { Enabled: true, HeadLocked: false } && Math.Abs(x.Pitch) < 8).Select(x => SpaceLayout.BoxOf(x, Ws.Surface)).ToList();
        if (row.Count > 0)
        {
            double half = SpaceLayout.BoxOf(s, Ws.Surface).HalfU, right = row.Max(b => b.U + b.HalfU), left = row.Min(b => b.U - b.HalfU);
            (s.Yaw, s.Pitch) = right + half <= 90 ? (right + half + SpaceLayout.Gap, 0) : left - half >= -90 ? (left - half - SpaceLayout.Gap, 0) : (0, 30);
        }
        SpaceLayout.Resolve(s, Ws.Screens, Ws.Surface);
        if (s.Source == ScreenSource.Virtual) s.Name = $"Монитор {Ws.Screens.Count + 1}";
        Ws.Screens.Add(s);
        _selected = s;
        if (s.Source == ScreenSource.Virtual) ModesChanged(); else SceneMoved();
        ShowPage();
    }

    private List<ScreenConfig> NewScreens(string layout, int hz) => Layouts.Build(layout, hz, Ws.Surface, _session.HostScreens(), Ws.FovDiagonal);

    private static readonly string[] PresetNames = ["Качество — всё на максимум", "Баланс — ×1,5, боковые 30 раз в секунду", "Игра — ×1, боковые 10 раз, каждый второй кадр"];

    private void SetPreset(LoadPreset preset)
    {
        double density = Ws.Density;
        Ws.Apply(preset);
        _session.Engine?.ShowHint(HintImage.Draw($"Нагрузка: {PresetNames[(int)preset]}"), 3);
        SceneChanged();
        // Мониторы перестраиваются, только если меняется их плотность.
        if (density != Ws.Density) SetDensity(Ws.Density);
        Dispatcher.BeginInvoke(ShowPage);
    }

    /// <summary>Отодвигает или приближает все экраны разом.</summary>
    private void ScaleScreens(double factor)
    {
        SpaceLayout.Scale(Ws.Screens, factor, Ws.Surface);
        SceneMoved();
    }

    private void StepScreens(double factor)
    {
        ScaleScreens(factor);
        _session.Engine?.ShowHint(HintImage.Draw($"Расстояние до экранов: {SpaceLayout.MeanDistance(Ws.Screens):0.00} м"), 1.5);
        if (_nav.SelectedIndex == 0) ShowPage();
    }

    /// <summary>Мониторы рисуют текст плотнее пикселей очков. Действует сразу: иначе кажется, что ничего не произошло.</summary>
    private void SetDensity(double density)
    {
        Ws.Density = density;
        _saveNeeded = true;
        if (_session.Active) Run(async () => { await _session.ApplyMonitorsAsync(); ShowPage(); });
    }

    /// <summary>Экраны отодвинули, и буквы стали мелкими: поднимает масштаб Windows виртуальных мониторов под расстояние.</summary>
    private void EnlargeText()
    {
        int[] steps = [100, 125, 150, 175, 200, 225, 250, 300];
        int changed = 0;
        foreach (var s in Ws.VirtualScreens)
        {
            double want = 100 * Math.Max(1, s.TexelsPerPixel(Ws.FovDiagonal, Ws.Zoom));
            int scale = steps.MinBy(p => Math.Abs(p - want));
            if (scale <= s.ScalePercent) continue;
            s.ScalePercent = scale;
            changed++;
        }
        if (changed == 0)
        {
            MessageBox.Show(this, "Буквы на виртуальных мониторах уже не мельче обычных. Масштаб настоящих экранов меняется в параметрах Windows.", Title);
            return;
        }
        _saveNeeded = true;
        if (_session.Active) Run(async () => { await _session.ApplyMonitorsAsync(); ShowPage(); });
        else ShowPage();
    }

    private void MakeSharp()
    {
        bool sized = Ws.Zoom == 100 && Ws.Screens.All(s => Math.Abs(s.TexelsPerPixel(Ws.FovDiagonal) * 100 / Math.Max(100, s.ScalePercent) - 1) < 0.01);
        if (sized && Ws.Density == 2)
        {
            MessageBox.Show(this, "Уже максимум: размер точно под очки, текст рисуется вдвое плотнее.\n\nЕсли буквы всё ещё не нравятся, подвигайте «Резкость текста» на странице «Изображение». Настоящие экраны и окна программ плотнее не станут: у них своё разрешение.", Title);
            return;
        }
        foreach (var s in Ws.Screens) s.SetPixelPerfect(Ws.FovDiagonal);
        Ws.Zoom = 100;
        SpaceLayout.Tidy(Ws.Screens, Ws.Surface);
        SceneMoved();
        SetDensity(2);
        ShowPage();
    }

    /// <summary>Чёткий размер и место, где экран не задевает соседей.</summary>
    private void Fit(ScreenConfig s) { s.SetPixelPerfect(Ws.FovDiagonal); SpaceLayout.Resolve(s, Ws.Screens, Ws.Surface); }

    private string SharpnessOf(ScreenConfig s) => (s.TexelsPerPixel(Ws.FovDiagonal, Ws.Zoom) * 100 / Math.Max(100, s.ScalePercent)) switch
    {
        > 1.05 and var r => $"Сейчас мельче чёткого в {r:0.0#} раза: текст теряет детали.",
        < 0.95 and var r => $"Сейчас крупнее чёткого в {1 / r:0.0#} раза.",
        _ => "Размер чёткий: точка экрана равна пикселю очков.",
    };

    /// <summary>Настоящий экран, которого в пространстве ещё нет. Основной обозначается пустым именем.</summary>
    private string UnusedHost()
    {
        var used = Ws.Screens.Where(s => s.Source == ScreenSource.Physical).Select(s => s.SourceName).ToHashSet();
        return used.Contains("") ? Session.Displays().FirstOrDefault(d => d is { IsHost: true, Primary: false } && !used.Contains(d.DeviceName))?.DeviceName ?? "" : "";
    }

    private void ShowHost(bool show)
    {
        _session.Config.ShowHostScreens = show;
        Ws.Screens.RemoveAll(s => s.Source == ScreenSource.Physical);
        if (show) Layouts.AddHost(Ws.Screens, _session.HostScreens(), Ws.Surface, Ws.FovDiagonal);
        SceneMoved();
        Dispatcher.BeginInvoke(ShowPage);
    }

    private void SelectWorkspace(string name)
    {
        _session.Config.ActiveWorkspace = name;
        _selected = null;
        ModesChanged();
        SceneChanged();
        Dispatcher.BeginInvoke(ShowPage);
    }

    private void AddWorkspace(Workspace w)
    {
        _session.Config.Workspaces.Add(w);
        _session.Config.Normalize();
        SelectWorkspace(w.Name);
    }

    private void RenameWorkspace(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == Ws.Name || _session.Config.Workspaces.Any(w => w.Name == name)) return;
        var w = Ws;
        w.Name = name;
        _session.Config.ActiveWorkspace = name;
        _saveNeeded = true;
        Dispatcher.BeginInvoke(ShowPage);
    }

    private void DeleteWorkspace()
    {
        if (_session.Config.Workspaces.Count < 2) { MessageBox.Show(this, "Это единственное пространство.", Title); return; }
        if (MessageBox.Show(this, $"Удалить «{Ws.Name}»?", Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _session.Config.Workspaces.Remove(Ws);
        SelectWorkspace(_session.Config.Workspaces[0].Name);
    }

    private void ExportWorkspace()
    {
        var d = new SaveFileDialog { Filter = "Пространство BeastSpace|*.beastspace.json", FileName = $"{string.Join('_', Ws.Name.Split(Path.GetInvalidFileNameChars()))}.beastspace.json" };
        if (d.ShowDialog(this) == true) File.WriteAllText(d.FileName, System.Text.Json.JsonSerializer.Serialize(Ws, ConfigStore.Json));
    }

    private void ImportWorkspace()
    {
        var d = new OpenFileDialog { Filter = "Пространство BeastSpace|*.json" };
        if (d.ShowDialog(this) != true) return;
        try
        {
            var w = System.Text.Json.JsonSerializer.Deserialize<Workspace>(File.ReadAllText(d.FileName), ConfigStore.Json);
            if (w?.Screens is null) throw new System.Text.Json.JsonException("в файле нет экранов");
            AddWorkspace(w);
        }
        catch (System.Text.Json.JsonException e) { MessageBox.Show(this, $"Файл не подходит: {e.Message}", Title); }
    }

    // ───────────── Изображение и слежение ─────────────

    private UIElement ImagePage()
    {
        var w = Ws;
        NumberRow Row(string label, double min, double max, double step, double value, string unit, Action<double> set) => new(label, min, max, step, value, unit, v => { set(v); SceneChanged(); });
        var page = new StackPanel();
        var around = new List<UIElement>
        {
            Ui.Row("Вокруг экранов", Ui.Combo(Backgrounds, w.Background, v => { if (v == SpaceBackground.Photo && w.BackgroundImage.Length == 0) { Dispatcher.BeginInvoke(ChoosePanorama); return; } w.Background = v; SceneChanged(); Dispatcher.BeginInvoke(ShowPage); })),
        };
        if (w.Background == SpaceBackground.Photo) around.Add(Ui.Row("Картинка", Ui.Wrap(Ui.Button("Выбрать…", ChoosePanorama), Ui.Label(Path.GetFileName(w.BackgroundImage), 12, color: Ui.Muted))));
        if (w.Background != SpaceBackground.None) around.Add(Row("Яркость фона", 5, 100, 1, w.BackgroundBrightness, "%", v => w.BackgroundBrightness = v));
        around.Add(Ui.Label("С фоном затемните линзы («Очки» → «Затемнение линз»), иначе сквозь него будет видна комната.", 12, color: Ui.Muted));
        page.Children.Add(Ui.Section("Фон", [.. around]));
        page.Children.Add(Ui.Section("Оптика",
            Ui.Row("Режим 3D", Ui.Combo([(StereoMode.Auto, "Авто — по видеорежиму очков"), (StereoMode.Mono, "2D — одна картинка на оба глаза"), (StereoMode.SideBySide, "3D — стереопара рядом")], w.Stereo, v => { w.Stereo = v; SceneChanged(); })),
            Ui.Wrap(Ui.Button(_session.IsStereoOn ? "Вернуть 2D (120 Гц)" : "Включить 3D в очках (60 Гц)", () => SetStereo(!_session.IsStereoOn)), Ui.Button("Тест IPD и глубины…", () => OpenCalibration(CalibrationStep.Depth)), Ui.Button("Мастер калибровки…", Calibrate)),
            Row("Поле зрения (диагональ)", 30, 100, 0.1, w.FovDiagonal, "°", v => w.FovDiagonal = v),
            Row("Расстояние между зрачками", 50, 80, 0.5, w.IpdMm, "мм", v => w.IpdMm = v),
            Ui.Check("Поменять левый и правый глаз местами (в 3D)", w.SwapEyes, v => { w.SwapEyes = v; SceneChanged(); }),
            Row("Общий масштаб", 25, 400, 1, w.Zoom, "%", v => w.Zoom = v),
            Row("Сдвиг по горизонтали", -15, 15, 0.1, w.OffsetX, "°", v => w.OffsetX = v),
            Row("Сдвиг по вертикали", -15, 15, 0.1, w.OffsetY, "°", v => w.OffsetY = v),
            Ui.Label("Если при повороте головы экраны «плывут», измерьте поле зрения мастером: у Beast паспортные 58°, у вашей пары может быть чуть иначе.", 12, color: Ui.Muted)));
        page.Children.Add(Ui.Section("Картинка",
            Row("Резкость текста", 0, 150, 1, w.Sharpness, "%", v => w.Sharpness = v),
            Ui.Label("Лесенка на буквах или мыло? «Экраны» → «Сделать все чёткими»: мониторы станут рисовать текст вдвое плотнее. Резкость больше 25 % подчёркивает буквы, но возвращает мерцание.", 12, color: Ui.Muted),
            Ui.Check("Убирать красно-голубую кайму у букв (ClearType)", w.CleanText, v => { w.CleanText = v; SceneChanged(); }),
            Row("Яркость", 10, 150, 1, w.Brightness, "%", v => w.Brightness = v),
            Row("Контраст", 50, 200, 1, w.Contrast, "%", v => w.Contrast = v),
            Row("Насыщенность", 0, 200, 1, w.Saturation, "%", v => w.Saturation = v),
            Row("Гамма", 50, 200, 1, w.Gamma, "%", v => w.Gamma = v),
            Row("Тёплый оттенок", 0, 100, 1, w.Warmth, "%", v => w.Warmth = v)));
        page.Children.Add(Ui.Section("Внимание",
            Row("Затемнять остальные экраны", 0, 95, 1, w.DimUnfocused, "%", v => w.DimUnfocused = v),
            Ui.Check("Рамка вокруг экрана, на который смотрю", w.FocusBorder, v => { w.FocusBorder = v; SceneChanged(); }),
            Ui.Check("Вертикальная синхронизация (без разрывов кадра)", w.VSync, v => { w.VSync = v; SceneChanged(); }),
            Ui.Check("Усиленная защита от полос и разрывов (задержка больше на кадр)", w.TearGuard, v => { w.TearGuard = v; SceneChanged(); }),
            Ui.Check("Беречь видеокарту: рисовать каждый второй кадр", w.HalfRate, v => { w.HalfRate = v; SceneChanged(); }),
            Ui.Wrap(Ui.Button("Сбросить изображение", () =>
            {
                var d = new Workspace();
                (w.Stereo, w.FovDiagonal, w.IpdMm, w.SwapEyes, w.Zoom, w.OffsetX, w.OffsetY) = (d.Stereo, d.FovDiagonal, d.IpdMm, false, d.Zoom, 0, 0);
                (w.Sharpness, w.Brightness, w.Contrast, w.Saturation, w.Gamma, w.Warmth, w.DimUnfocused, w.FocusBorder, w.VSync, w.TearGuard, w.HalfRate) = (d.Sharpness, 100, 100, 100, 100, 0, 0, false, true, true, false);
                w.CleanText = true;
                SceneChanged();
                ShowPage();
            }))));
        return page;
    }

    private TextBlock? _audioStatus;

    private UIElement AudioPage()
    {
        var a = _session.Config.Audio;
        void Apply() { _saveNeeded = true; _session.RefreshAudio(); }
        var rows = new List<UIElement>
        {
            Ui.Row("Передавать", Ui.Combo([(AudioMode.Off, "Выключено"), (AudioMode.All, "Весь звук"), (AudioMode.Apps, "Выбранные приложения")], a.Mode, v => { a.Mode = v; Apply(); ShowPage(); })),
            new NumberRow("Громкость передачи", 0, 100, 1, a.Volume, "%", v => { _session.SetAudioVolume(v); _saveNeeded = true; }),
            (_audioStatus = Ui.Label(_session.AudioStatus, 12, color: Ui.Muted)),
        };
        if (a.Mode == AudioMode.All) rows.Add(Ui.Check("Не играть в колонках этого компьютера, пока звук идёт в наушники", a.Silence, v => { a.Silence = v; Apply(); }));
        if (a.Mode == AudioMode.Apps) rows.Add(Ui.Label("В колонках этого компьютера выбранные приложения тоже слышно: Windows не даёт выключить их по отдельности, не потеряв звук и в наушниках.", 12, color: Ui.Muted));
        try
        {
            rows.Add(Ui.Row("Наушники", Ui.Combo(Wasapi.Outputs().Select(d => (d.Id, d.Name)).Prepend(("", "Очки (в том числе через мост)")), a.Output, v => { a.Output = v; Apply(); })));
            if (a.Mode == AudioMode.Apps)
            {
                var names = AudioRouter.Processes().Select(p => p.Name).Concat(a.Apps).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
                var filter = new TextBox { MinHeight = 32 };
                var list = new StackPanel();
                void Filter()
                {
                    list.Children.Clear();
                    foreach (var name in names.Where(n => n.Contains(filter.Text, StringComparison.OrdinalIgnoreCase)))
                        list.Children.Add(Ui.Check(name, a.Apps.Contains(name, StringComparer.OrdinalIgnoreCase), yes =>
                        {
                            a.Apps.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                            if (yes) a.Apps.Add(name);
                            Apply();
                        }));
                }
                filter.TextChanged += (_, _) => Filter();
                rows.Add(Ui.Row("Поиск приложения", filter));
                rows.Add(Ui.Button("Обновить список", ShowPage));
                rows.Add(new ScrollViewer { Content = list, MaxHeight = 350, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
                Filter();
            }
        }
        catch (Exception e) { rows.Add(Ui.Label(e.Message, color: Ui.Warn)); }
        return Ui.Section("Маршрутизация звука", [.. rows]);
    }

    private void SetFollow(FollowMode mode)
    {
        _session.Gaze.LetGo();
        Ws.Follow = mode;
        if (mode != FollowMode.HeadLocked)
            foreach (var screen in Ws.Screens.Where(s => s.Enabled)) screen.HeadLocked = false;
        SceneChanged();
        if (mode != FollowMode.HeadLocked) _session.Recenter();
        string label = mode switch
        {
            FollowMode.HeadLocked => "Перед глазами",
            FollowMode.Anchored => "Закреплено в пространстве",
            _ => "Плавное следование"
        };
        Log.Info($"Слежение: {label}.");
        _session.Engine?.ShowHint(HintImage.Draw(label), 1.5);
        if (_nav.SelectedIndex is 0 or 2) Dispatcher.BeginInvoke(ShowPage);
    }

    private UIElement TrackingPage()
    {
        var w = Ws;
        NumberRow Row(string label, double min, double max, double step, double value, string unit, Action<double> set) => new(label, min, max, step, value, unit, v => { set(v); SceneChanged(); });
        var page = new StackPanel();
        page.Children.Add(CalibrationSection());
        page.Children.Add(Ui.Section("Поведение экранов",
            Ui.Row("Режим", Ui.Combo([(FollowMode.Anchored, "Закреплены в пространстве (3DoF)"), (FollowMode.SmoothFollow, "Плавно следуют за взглядом"), (FollowMode.HeadLocked, "Жёстко перед глазами")], w.Follow, SetFollow)),
            Row("Начинать следовать после", 2, 60, 1, w.FollowThreshold, "°", v => w.FollowThreshold = v),
            Row("Скорость следования", 0.5, 12, 0.1, w.FollowSpeed, "", v => w.FollowSpeed = v),
            Ui.Check("Центрировать и по высоте", w.RecenterPitch, v => { w.RecenterPitch = v; SceneChanged(); }),
            Ui.Check("Не наклонять картинку вместе с головой", w.LockRoll, v => { w.LockRoll = v; SceneChanged(); }),
            Ui.Check("Модель шеи: экраны стоят на месте и при повороте головы", w.NeckModel, v => { w.NeckModel = v; SceneChanged(); })));
        page.Children.Add(Ui.Section("Датчики",
            Row("Сглаживание дрожания", 0, 100, 1, w.Smoothing, "%", v => w.Smoothing = v),
            Row("Упреждение движения", 0, 60, 1, w.PredictionMs, "мс", v => w.PredictionMs = v),
            Ui.Row("Частота датчиков", Ui.Combo(VitureProtocol.ImuRates.Select((hz, i) => (i, $"{hz} Гц")), _session.Config.Glasses.ImuRateCode, v =>
            {
                _session.Config.Glasses.ImuRateCode = v;
                _saveNeeded = true;
                if (_session.Glasses is { } g) Run(() => g.StartImuAsync(v));
            })),
            Ui.Label("Экраны едут вслед за головой — увеличьте упреждение. Забегают вперёд — уменьшите. Дрожат в покое — добавьте сглаживание.", 12, color: Ui.Muted)));
        return page;
    }

    private Border CalibrationSection()
    {
        var done = _session.Config.Glasses.Calibrated;
        var rows = new List<UIElement> { Ui.Wrap(Ui.Button("Открыть мастер калибровки", Calibrate, true), Ui.Label(done.Count == 0 ? "Ещё не проходили. Займёт около десяти минут, каждый шаг проверяет сам себя." : "", 13, color: Ui.Muted)) };
        foreach (var r in done.OrderBy(r => r.Step))
            rows.Add(Ui.Row($"{(r.Good ? "✓" : "✗")} {r.When:dd.MM HH:mm}", Ui.Label(r.Text, 13, color: r.Good ? Ui.Text : Ui.Warn)));
        if (_session.Glasses?.Adjustment is { } a && a != SensorAdjustment.None)
            rows.Add(Ui.Wrap(Ui.Label($"Поправки датчика: поворот ×{a.YawScale:F4}, горизонт {a.RollDeg:+0.0;−0.0;0}°.", 12, color: Ui.Muted),
                Ui.Button("Сбросить поправки", () => Run(async () => { await _session.Glasses!.AdjustAsync(SensorAdjustment.None); done.RemoveAll(r => r.Step is CalibrationStep.Turn or CalibrationStep.Level); _saveNeeded = true; ShowPage(); }))));
        return Ui.Section("Калибровка", [.. rows]);
    }

    // ───────────── Очки ─────────────

    private UIElement GlassesPage()
    {
        var page = new StackPanel();
        var cfg = _session.Config.Glasses;
        page.Children.Add(Ui.Section("При запуске вывода",
            Ui.Row("Видеорежим", Ui.Combo(VitureProtocol.VideoModes.Select(m => (m.Code, m.Name)), cfg.VideoMode, v => { cfg.VideoMode = v; _saveNeeded = true; })),
            Ui.Check("Переключать очки в этот режим", cfg.SetModeOnStart, v => { cfg.SetModeOnStart = v; _saveNeeded = true; }),
            Ui.Check("Возвращать прежние настройки после остановки", cfg.RestoreOnStop, v => { cfg.RestoreOnStop = v; _saveNeeded = true; })));
        var live = new StackPanel();
        live.Children.Add(Ui.Label(_session.Glasses is null ? "Очки не найдены. Подключите Beast кабелем USB-C и закройте SpaceWalker." : "Читаю настройки очков…", color: Ui.Muted));
        page.Children.Add(live);
        if (_session.Glasses is { } g) FillGlasses(live, g);
        return page;
    }

    private async void FillGlasses(StackPanel panel, GlassesLink g)
    {
        GlassesState s;
        try { s = await g.ReadStateAsync(); }
        catch (Exception e) { Log.Error("Чтение настроек очков", e); return; }
        if (!ReferenceEquals(_session.Glasses, g) || _nav.SelectedIndex != 3) return;
        panel.Children.Clear();

        NumberRow Level(string label, int min, int max, int value, ushort set, ushort report)
        {
            // Ползунок шлёт команды быстрее, чем очки отвечают: отправляем только последнее значение.
            int wanted = value;
            bool sending = false;
            var row = new NumberRow(label, min, max, 1, Math.Max(min, value), "", async v =>
            {
                wanted = (int)v;
                if (sending) return;
                sending = true;
                try { int sent; do { sent = wanted; await SendLevel(g, set, sent); } while (sent != wanted); }
                finally { sending = false; }
            }) { IsEnabled = value >= 0 };
            if (report != 0) _glassesRows[report] = row;
            return row;
        }

        panel.Children.Add(Ui.Section("Экран и звук",
            Level("Яркость", 0, VitureProtocol.MaxBrightness, s.Brightness, VitureProtocol.SetBrightness, VitureProtocol.ReportBrightness),
            Level("Затемнение линз", 0, VitureProtocol.MaxFilm, s.Film, VitureProtocol.SetFilm, VitureProtocol.ReportFilm),
            Level("Громкость", 0, VitureProtocol.MaxVolume, s.Volume, VitureProtocol.SetVolume, VitureProtocol.ReportVolume),
            Level("Заполнение подсветки", 1, 99, s.DutyCycle, VitureProtocol.SetDutyCycle, 0),
            Ui.Label("Меньшее заполнение делает движение чётче, но темнее.", 12, color: Ui.Muted)));
        panel.Children.Add(Ui.Section("Встроенный режим очков (когда BeastSpace не выводит картинку)",
            Ui.Row("Видеорежим сейчас", Ui.Combo(VitureProtocol.VideoModes.Select(m => (m.Code, m.Name)), (byte)Math.Max(0, s.VideoMode), v => Run(() => _session.SwitchVideoModeAsync(g, v)))),
            Ui.Row("Слежение очков", Ui.Combo([(0, "Выключено"), (1, "3DoF — закрепить картинку"), (2, "Плавное следование")], s.Dof, v => Run(() => g.SetAsync(VitureProtocol.SetDof, (byte)v)))),
            Level("Размер картинки", 0, 4, s.Size, VitureProtocol.SetSize, 0),
            Level("Расстояние", 1, 9, s.Distance, VitureProtocol.SetDistance, 0),
            Ui.Check("Картинка в углу (Side Mode)", s.SideMode == 1, v => Run(() => g.SetAsync(VitureProtocol.SetSideMode, (byte)(v ? 1 : 0)))),
            Ui.Wrap(Ui.Button("Центрировать в очках", () => Run(() => g.SetAsync(VitureProtocol.Recenter, 0))))));
        panel.Children.Add(Ui.Section("Устройство",
            Ui.Row("Прошивка", Ui.Label(s.Firmware)),
            Ui.Row("USB", Ui.Label($"35CA:{g.ProductId:X4}")),
            Ui.Row("Датчик ношения", Ui.Label(s.Worn switch { true => "надеты", false => "сняты", _ => "нет данных" })),
            Ui.Row("Температура датчика", Ui.Label($"{g.Temperature:F1} °C"))));
    }

    // ───────────── Клавиши ─────────────

    private static readonly Dictionary<HotkeyAction, string> ActionNames = new()
    {
        [HotkeyAction.Recenter] = "Центрировать экраны", [HotkeyAction.ToggleOutput] = "Скрыть / показать картинку", [HotkeyAction.CycleFollow] = "Сменить режим следования",
        [HotkeyAction.CursorToGaze] = "Курсор туда, куда смотрю", [HotkeyAction.FocusScreenHere] = "Экран с курсором — сюда", [HotkeyAction.ZoomIn] = "Крупнее", [HotkeyAction.ZoomOut] = "Мельче",
        [HotkeyAction.BrightnessUp] = "Яркость очков +", [HotkeyAction.BrightnessDown] = "Яркость очков −", [HotkeyAction.FilmDarker] = "Линзы темнее", [HotkeyAction.FilmLighter] = "Линзы светлее",
        [HotkeyAction.NextWorkspace] = "Следующее пространство",
        [HotkeyAction.GazeCursor] = "Режим курсора взглядом", [HotkeyAction.GazeMove] = "Режим расстановки взглядом", [HotkeyAction.GazeLeft] = "Левый щелчок / взять экран", [HotkeyAction.GazeRight] = "Правый щелчок / что меняет голова",
        [HotkeyAction.ScreensCloser] = "Все экраны ближе", [HotkeyAction.ScreensFarther] = "Все экраны дальше", [HotkeyAction.NextPreset] = "Следующий режим нагрузки",
        [HotkeyAction.Content3D] = "Формат 3D у экрана, на который смотрю", [HotkeyAction.NextBackground] = "Следующий фон",
        [HotkeyAction.GazeHold] = "Зажать или отпустить левую кнопку", [HotkeyAction.GazeTouch] = "Палец на экране (прокрутка взглядом)",
    };

    // ───────────── Управление взглядом ─────────────

    private UIElement GazePage()
    {
        var c = _session.Config.Gaze;
        var page = new StackPanel();
        string left = c.SwapClicks ? "правый щелчок" : "левый щелчок", right = c.SwapClicks ? "левый щелчок" : "правый щелчок";
        TextBlock Text(string t) { var l = Ui.Label(t, 13); l.Margin = new Thickness(0, 2, 0, 2); return l; }
        var keys = _session.Gaze;
        page.Children.Add(Ui.Section("Управление с клавиатуры",
            Text($"{keys.Key(HotkeyAction.GazeCursor)} — курсор вкл/выкл · {keys.Key(HotkeyAction.GazeMove)} — расстановка вкл/выкл"),
            Text($"{keys.Key(HotkeyAction.GazeLeft)} — левый щелчок · {keys.Key(HotkeyAction.GazeRight)} — правый · {keys.Key(HotkeyAction.GazeHold)} — зажать · {keys.Key(HotkeyAction.GazeTouch)} — касание"),
            Text("Долгое R1 — центрировать даже без кнопок мыши. Короткое R1 переключает все экраны между привязкой к месту и режимом перед глазами. При снятии очков режим выключается.")));
        page.Children.Add(Ui.Section("Дополнительно · кнопки очков",
            Ui.Check("Управлять мышью и экранами кнопками очков", c.Buttons, v => { _session.Gaze.Stop(); c.Buttons = v; _saveNeeded = true; }),
            Ui.Label("L+ и L− — кнопки яркости и громкости, R+ и R− — затемнения линз, R1 — встроенного 3DoF.", 12, color: Ui.Muted),
            Text("Включайте только для щелчков с очков. Яркость и громкость могут на миг измениться.")));
        page.Children.Add(Ui.Section("Режим курсора: мышь идёт за взглядом",
            Text($"L+ — {left}. L− — {right}. Два быстрых нажатия — двойной щелчок."),
            Text("R+ — зажать левую кнопку, ещё раз — отпустить: так переносят окна и выделяют текст."),
            Text("R− — приложить палец к экрану, ещё раз — убрать: страница прокручивается вслед за взглядом."),
            Text("Возьмётесь за обычную мышь — взгляд уступит ей, пока снова не поведёте головой."),
            new NumberRow("Плавность курсора", 0, 100, 1, c.Smoothing, "%", v => { c.Smoothing = v; _saveNeeded = true; }),
            Ui.Check("Поменять левый и правый щелчок местами", c.SwapClicks, v => { c.SwapClicks = v; _saveNeeded = true; Dispatcher.BeginInvoke(ShowPage); })));
        page.Children.Add(Ui.Section("Расстановка экранов взглядом",
            Text("L+ — взять экран, на который смотрите, и поставить его. Экраны не заезжают друг на друга и прилипают краями."),
            Text("L−, пока экран взят, — что меняет голова: место, наклон, расстояние. Без взятого экрана — выровнять его и сделать чётким."),
            Text("R+ и R− — крупнее и мельче."),
            Text("Если взятый экран 20 секунд не ставят, он возвращается на прежнее место, а кнопки снова становятся обычными.")));
        page.Children.Add(Ui.Section("Без кнопок очков",
            Text("То же самое делают горячие клавиши, их можно сменить на странице «Клавиши»."),
            Ui.Check("Показывать подсказки в очках", c.Hints, v => { c.Hints = v; _saveNeeded = true; }),
            Ui.Label("Отключить свои кнопки Beast не умеет, поэтому в этих режимах программа сразу возвращает яркость, громкость и затемнение назад. Значок настройки в самих очках может мелькнуть. Нажимайте коротко: долгое нажатие L+ открывает меню очков. Если нажатие не срабатывает, нажмите все кнопки по разу и отправьте логи: каждое сообщение очков туда попадает.", 12, color: Ui.Muted)));
        return page;
    }

    private UIElement HotkeysPage()
    {
        var failed = _hotkeys?.Register(_session.Config.Hotkeys) ?? [];
        var rows = _session.Config.Hotkeys.Select(h =>
        {
            var box = new TextBox { Text = h.Keys, IsReadOnly = true, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center, Foreground = failed.Contains(h.Action) ? Ui.Warn : Ui.Text };
            box.GotKeyboardFocus += (_, _) => { _hotkeys?.Clear(); box.Text = "Нажмите сочетание… (Delete — убрать)"; };
            box.LostKeyboardFocus += (_, _) => { box.Text = h.Keys; RegisterHotkeys(); };
            box.PreviewKeyDown += (_, e) =>
            {
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (key is Key.Tab) return;
                e.Handled = true;
                if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
                if (key is Key.Delete or Key.Back) h.Keys = "";
                else if (Keyboard.Modifiers == ModifierKeys.None && key is < Key.F1 or > Key.F24) return;
                else h.Keys = Hotkeys.Format(Keyboard.Modifiers, key);
                _saveNeeded = true;
                Dispatcher.BeginInvoke(ShowPage);
            };
            return (UIElement)Ui.Row(ActionNames[h.Action] + (failed.Contains(h.Action) ? " (занято)" : ""), box);
        }).ToList();
        rows.Add(Ui.Wrap(Ui.Button("Вернуть стандартные", () => { _session.Config.Hotkeys = AppConfig.DefaultHotkeys(); _saveNeeded = true; ShowPage(); })));
        return Ui.Section("Горячие клавиши работают поверх любых программ", [.. rows]);
    }

    // ───────────── Мост ─────────────

    private string BridgeStatus()
    {
        var c = _session.Config.Bridge;
        if (_session.Host is { Client: not null } h) return $"Очками этого компьютера пользуется «{h.ClientName}»{(h.Viewer?.Stats is { } v ? $" · показ {v.Fps:F0} кадр/с, приходит {v.DecodedFps:F0}" : "")}. Не закрывайте программу и не давайте компьютеру уснуть.";
        if (!c.UseRemote) return _session.Glasses is null ? "Очков здесь нет. Выберите в списке компьютер, к которому они подключены." : "Очки подключены к этому компьютеру. Чтобы работать с ними на другом, нажмите рядом с ним «Отдать очки».";
        if (_session.Bridge is not { } b) return _session.BridgeError.Length > 0 ? _session.BridgeError : "Подключаюсь…";
        string display = b.Display is { } d ? $"дисплей {d.Width}×{d.Height} · {d.Hz} Гц" : "дисплей очков там не найден";
        return $"Подключено к «{PeerTitle(c.Current)}»: {(b.Glasses is null ? "очки туда не подключены" : _session.Active ? "очки на связи" : "очки на связи, нажмите «▶ В очки»")}, {display}{(b.State is { Error.Length: > 0 } s ? $". Ошибка: {s.Error}" : "")}";
    }

    private string BridgeButtons() => $"{_session.Host is null}|{_session.Host?.Client is null}|{_session.Host?.Obstacle}|{string.Join(',', _session.Config.Bridge.Trusted.Select(p => p.Id))}";

    private static string PeerTitle(BridgePeer? p) => p is null ? "" : p.Name.Length > 0 ? p.Name : p.Address;

    /// <summary>Поиск компьютеров идёт сам по себе и не мешает работать с окном.</summary>
    private async void StartNetwork()
    {
        try
        {
            await _session.StartNetworkAsync();
        }
        catch (Exception e) { Log.Error("Поиск компьютеров", e); }
    }

    private async Task UnblockAsync()
    {
        await Task.Run(() => { Firewall.Unblock(); _session.Host?.CheckFirewall(); });
        Refresh();
    }

    private void Switch(Func<Task> action) => Run(async () => { try { await action(); } finally { _saveNeeded = true; if (_nav.SelectedIndex == BridgeIndex) ShowPage(); } });
    private int BridgeIndex => Array.FindIndex(_pages, p => p.Title == "Мост");

    private void ConnectTo(BridgeDevice device) => Pair(device, _session.ConnectToAsync);
    private void GiveTo(BridgeDevice device) => Pair(device, _session.GiveToAsync);

    private void Pair(BridgeDevice device, Func<BridgeDevice, Action<string>, CancellationToken, Task> action) => Switch(async () =>
    {
        using var cancel = new CancellationTokenSource();
        Window? waiting = null;
        bool done = false;
        try
        {
            await action(device, digits => Dispatcher.Invoke(() => waiting = PairWindow.ShowWaiting(this, device.Name, digits, () => { if (!done) cancel.Cancel(); })), cancel.Token);
        }
        // Пользователь сам закрыл окно с цифрами: сообщать не о чем.
        catch (Exception e) when (cancel.IsCancellationRequested && BridgeConnection.IsLinkError(e)) { }
        finally { done = true; waiting?.Close(); }
    });

    /// <summary>Обновляет список, только когда в нём что-то изменилось: иначе кнопка пропадала бы из-под курсора.</summary>
    private void RefreshDevices()
    {
        var c = _session.Config.Bridge;
        var devices = _session.Network?.Devices ?? [];
        // Очков здесь нет, а у кого-то в сети они свободны: предлагаем сразу, без похода в настройки.
        _offered = c.UseRemote || _session.Glasses is not null || _session.Host?.Client is not null ? null : devices.FirstOrDefault(d => d is { Glasses: true, Busy: false, Protocol: BridgeConfig.Protocol });
        _take.Visibility = _offered is null ? Visibility.Collapsed : Visibility.Visible;
        _take.Content = $"Взять очки с «{_offered?.Name}»";
        _take.IsEnabled = !_busy;

        if (_devices is null) return;
        string? current = c.UseRemote ? c.Current?.Id : null;
        string shown = $"{current}|{_session.Bridge is null}|{_busy}|{_session.Glasses is GlassesDevice}|{_session.Host?.Client}|{_session.Host?.Obstacle}|{string.Join('\n', devices.Select(d => d.Key))}";
        if (shown == _devicesShown && _devices.Children.Count > 0) return;
        _devicesShown = shown;
        _devices.Children.Clear();
        foreach (var d in devices)
        {
            string client = _session.Host?.ClientId ?? "";
            var row = d.Protocol != BridgeConfig.Protocol ? DeviceRow(d, "Подключиться", null)
                : d.Id == current ? DeviceRow(d, "Отключиться", () => Switch(() => _session.UseRemoteAsync(false)), true)
                : d.Id == client ? DeviceRow(d, "Забрать очки", TakeBack, true)
                // Очки здесь, а там их нет: направление может быть только одно.
                : _session.Glasses is GlassesDevice && !d.Glasses ? DeviceRow(d, "Отдать очки", () => GiveTo(d))
                : DeviceRow(d, "Подключиться", () => ConnectTo(d));
            _devices.Children.Add(row);
        }
        // Выбранный компьютер может быть выключен или не виден: отключиться от него всё равно надо уметь.
        if (c.UseRemote && c.Current is { } peer && devices.All(d => d.Id != peer.Id)) _devices.Children.Add(DeviceRow(PeerTitle(peer), $"{peer.Address} · {(_session.Bridge is null ? "сейчас не отвечает" : "на связи")}", "Отключиться", () => Switch(() => _session.UseRemoteAsync(false)), true));
        if (_devices.Children.Count == 0) _devices.Children.Add(Ui.Label("Пока никого. Запустите BeastSpace на другом компьютере в этой же сети: он появится здесь сам через несколько секунд.", 13, color: Ui.Muted));
    }

    private static string DeviceState(BridgeDevice d) => string.Join(" · ", new[]
    {
        d.Laptop ? "ноутбук" : "компьютер",
        !d.Glasses ? "очки не подключены" : d.Busy ? "очки подключены, сейчас заняты" : "очки подключены, свободны",
        d.Addresses.FirstOrDefault() ?? "",
        d.Protocol == BridgeConfig.Protocol ? $"версия {d.Version}" : $"версия {d.Version} не подходит, обновите BeastSpace на обоих",
    }.Where(t => t.Length > 0));

    private void TakeBack() => Switch(() => { _session.Host?.Release(); return Task.CompletedTask; });

    private Border DeviceRow(BridgeDevice d, string action, Action? run, bool current = false) => DeviceRow(d.Name, DeviceState(d), action, run, current);

    private Border DeviceRow(string name, string state, string action, Action? run, bool current)
    {
        var button = Ui.Button(action, () => run?.Invoke(), !current);
        button.IsEnabled = !_busy && run is not null;
        button.Margin = new Thickness(12, 0, 0, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel();
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button);
        row.Children.Add(new StackPanel { Children = { Ui.Label(name, 15, true), Ui.Label(state, 12, color: Ui.Muted) } });
        return new Border { Background = Ui.Back, BorderBrush = current ? Ui.Accent : Ui.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8), Child = row };
    }

    private UIElement BridgePage()
    {
        var c = _session.Config.Bridge;
        var page = new StackPanel();
        _bridgeButtons = BridgeButtons();
        _bridgeStatus = Ui.Label(BridgeStatus());
        var state = new List<UIElement> { _bridgeStatus };
        if (_session.Host is { Client: not null }) state.Add(Ui.Wrap(Ui.Button("Забрать очки", TakeBack)));
        page.Children.Add(Ui.Section("Состояние", [.. state]));

        _devices = new StackPanel();
        page.Children.Add(Ui.Section("Компьютеры в сети",
            Ui.Label("Все, где сейчас запущен BeastSpace. Очки могут быть подключены к одному компьютеру, а мониторы и программы — работать на другом: выберите здесь тот, где очки, или отдайте свои.", 12, color: Ui.Muted),
            new Border { Height = 10 }, _devices,
            Ui.Wrap(Ui.Button("Искать ещё раз", () => _session.Network?.Search())),
            new NumberRow("Качество, Мбит/с", 20, 400, 10, c.BitrateMbps, "", v => { c.BitrateMbps = (int)v; _saveNeeded = true; }),
            Ui.Label("Для провода 120–250, для Wi-Fi 50–100. Действует со следующего подключения.", 12, color: Ui.Muted),
            Ui.Check("Повышенная чёткость букв: кадр плотнее дисплея очков", c.Detail > 1, v => { c.Detail = v ? Reprojection.FineDetail : 1; _saveNeeded = true; }),
            Ui.Label("Действует со следующего запуска вывода. Если компьютер с очками не успевает, выключится сама.", 12, color: Ui.Muted)));
        if (_session.Network is { Devices.Count: 0 } network) network.Search();

        var own = new List<UIElement>
        {
            Ui.Check("Показывать этот компьютер другим и принимать от них просьбы", c.Visible, v => Switch(() => _session.SetVisibleAsync(v))),
            Ui.Row("Имя в сети", Ui.Input(BridgeHost.DisplayName(c), v =>
            {
                string name = BridgeBeacon.CleanName(v);
                c.Name = name == Environment.MachineName ? "" : name;
                _saveNeeded = true;
                _session.Network?.Announce();
            })),
            Ui.Label("Незнакомый компьютер получит очки, только если вы разрешите это здесь. Соединение зашифровано и работает только внутри вашей сети.", 12, color: Ui.Muted),
        };
        if (_session.Host is { Obstacle.Length: > 0 } blocked)
        {
            own.Add(Ui.Label($"{blocked.Obstacle} Отдать очки это не мешает: программа подключится к другому компьютеру сама.", 13, color: Ui.Warn));
            if (blocked.IsBlocked) own.Add(Ui.Wrap(Ui.Button("Снять запрет", () => Switch(UnblockAsync))));
        }
        foreach (var peer in c.Trusted)
        {
            var forget = Ui.Button("Забыть", () => { c.Trusted = [.. c.Trusted.Where(p => p != peer)]; _saveNeeded = true; ShowPage(); });
            forget.HorizontalAlignment = HorizontalAlignment.Left;
            own.Add(Ui.Row($"Разрешено: {PeerTitle(peer)}", forget));
        }
        page.Children.Add(Ui.Section("Этот компьютер", [.. own]));

        var code = new TextBox { MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        var manual = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        manual.Children.Add(Ui.Label("Если роутер не даёт компьютерам видеть друг друга, введите код со страницы «Мост» того компьютера, где очки.", 12, color: Ui.Muted));
        manual.Children.Add(Ui.Row("Код того компьютера", code));
        manual.Children.Add(Ui.Wrap(Ui.Button("Подключиться по коду", () =>
        {
            if (BridgeCode.Parse(code.Text) is not { } parsed) { MessageBox.Show(this, "Код выглядит так: 192.168.1.20/ABCD-EFGH-JKMN-PQRS. Скопируйте его целиком.", Title); return; }
            Switch(() => _session.ConnectToAsync(parsed));
        })));
        if (_session.Host is { } host)
        {
            string text = host.Code;
            manual.Children.Add(Ui.Row("Код этого компьютера", new TextBox { Text = text, IsReadOnly = true, MinHeight = 32, FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center }));
            manual.Children.Add(Ui.Wrap(Ui.Button("Скопировать", () => Clipboard.SetText(text)), Ui.Button("Новый код", () => { c.ShareSecret = BridgeCode.NewSecret(); _saveNeeded = true; ShowPage(); })));
        }
        page.Children.Add(Ui.Section("Нужного компьютера нет в списке?", new Expander { Header = Ui.Label("Подключиться по коду"), Content = manual }));
        Dispatcher.BeginInvoke(RefreshDevices);
        return page;
    }

    // ───────────── Система ─────────────

    private UIElement SystemPage()
    {
        var c = _session.Config;
        CheckBox Option(string text, bool value, Action<bool> set) => Ui.Check(text, value, v => { set(v); _saveNeeded = true; });
        var outputs = new List<(string, string)> { ("", "Авто — найти VITURE") };
        outputs.AddRange(Session.Displays().Where(d => !d.IsVirtual).Select(d => (d.DeviceName, d.Title)));
        if (outputs.All(o => o.Item1 != c.OutputDisplay)) outputs.Add((c.OutputDisplay, $"{c.OutputDisplay} (не подключён)"));
        _report = new TextBlock { Text = Diagnostics.Report(_session), FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12, Foreground = Ui.Text, TextWrapping = TextWrapping.Wrap };
        var page = new StackPanel();
        page.Children.Add(Ui.Section("Вывод",
            Ui.Row("Дисплей очков", Ui.Combo(outputs, c.OutputDisplay, v => { c.OutputDisplay = v; _saveNeeded = true; })),
            Ui.Row("Видеокарта мониторов", Ui.Combo(RenderEngine.AdapterNames().Select(n => (n, n)).Prepend(("", "Авто — та же, что у очков")), c.VirtualGpu, v => { c.VirtualGpu = v; _saveNeeded = true; })),
            Option("Не пускать курсор на экран очков", c.KeepCursorOffGlasses, v => c.KeepCursorOffGlasses = v),
            Option("Курсор сам переходит на экран, на который смотрю", c.CursorFollowsGaze, v => c.CursorFollowsGaze = v),
            Option("Расставлять мониторы в Windows так же, как в пространстве", c.ArrangeDesktop, v => c.ArrangeDesktop = v),
            Option("Оставлять виртуальные мониторы после остановки", c.KeepVirtualMonitors, v => c.KeepVirtualMonitors = v),
            Option("Совместимый захват (если экран чёрный или мерцает)", c.CompatibleCapture, v => c.CompatibleCapture = v)));
        page.Children.Add(Ui.Section("Обновления",
            Ui.Label($"Установлена версия {Updater.Current.ToString(3)}. Новые берутся с github.com и ставятся, только если подписаны автором.", 12, color: Ui.Muted),
            Option("Искать новую версию самостоятельно", c.CheckUpdates, v => c.CheckUpdates = v),
            Ui.Wrap(Ui.Button("Проверить сейчас", () => Run(async () =>
            {
                ShowUpdate(await Updater.CheckAsync());
                if (_newVersion is null) MessageBox.Show(this, "Установлена последняя версия.", Title);
                else await InstallUpdateAsync();
            })))));
        page.Children.Add(Ui.Section("Драйвер виртуальных мониторов",
            Ui.Label("Ставится сам при первом запуске с виртуальными мониторами. Windows один раз спросит разрешение на драйвер, подписанный SignPath Foundation.", 12, color: Ui.Muted),
            Ui.Wrap(Ui.Button("Установить сейчас", () => Run(() => Task.Run(VirtualDisplayDriver.Install))),
                Ui.Button("Удалить драйвер полностью", () =>
                {
                    if (MessageBox.Show(this, "Удалить драйвер и все виртуальные мониторы с этого компьютера?", Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                        Run(async () => { await _session.StopAsync(); await Task.Run(VirtualDisplayDriver.Uninstall); });
                }))));
        page.Children.Add(Ui.Section("Диагностика", _report, new Border { Height = 10 }, Ui.Wrap(
            Ui.Button("Скопировать", () => Clipboard.SetText(Diagnostics.Report(_session))),
            Ui.Button("Открыть журнал", () => { if (File.Exists(Log.FilePath)) Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); }),
            Ui.Button("Записать дрожание · 10 с", () => Run(async () =>
            {
                if (_session.Bridge is not { } link || _session.Engine?.Target is null)
                    throw new InvalidOperationException("Включите вывод через мост на ноутбук с BeastSpace 0.9.7 или новее.");
                if (MessageBox.Show(this, "Сохранятся три снимка изображения в очках и данные движения. Спрячьте личные данные. Смотрите прямо, не двигая головой. Файл останется на ПК.", "Замер дрожания", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                var data = await link.CaptureTraceAsync();
                var dir = Path.Combine(Log.Folder, "Motion");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"BeastSpace-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                await File.WriteAllBytesAsync(path, data);
                MessageBox.Show(this, $"Готово. Архив содержит снимки, не публикуйте его.\n{path}", "Замер дрожания");
            })),
            Ui.Button("Снимок кадра…", () => Run(async () =>
            {
                if (_session.Engine is not { } engine) throw new InvalidOperationException("Сначала запустите вывод или предпросмотр.");
                var image = await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var d = new SaveFileDialog { Filter = "PNG|*.png", FileName = "beastspace.png" };
                if (d.ShowDialog(this) == true) Diagnostics.SavePng(image, d.FileName);
            })))));
        return page;
    }
}
