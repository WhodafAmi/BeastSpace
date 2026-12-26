using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;

namespace BeastSpace.UI;

/// <summary>Мастер калибровки: шаги по очереди, у каждого измерение, проверка и понятный итог.</summary>
public sealed class CalibrationWindow : Window, ICalibrationStage
{
    private static readonly (CalibrationStep Step, string Title, string Why)[] Steps =
    [
        (CalibrationStep.Gyro, "Гироскоп", "Экраны не должны уезжать вбок сами собой."),
        (CalibrationStep.Turn, "Полный оборот", "Повернулись на 90° — экраны обязаны остаться ровно там, где стояли."),
        (CalibrationStep.Level, "Горизонт", "Датчик стоит в оправе чуть косо: без поправки экраны заваливаются при повороте."),
        (CalibrationStep.View, "Поле зрения", "Если программа ошибается в угле картинки, экраны «едут» при каждом повороте головы."),
        (CalibrationStep.Motion, "Задержка", "Экраны не должны ни отставать от головы, ни забегать вперёд."),
        (CalibrationStep.Depth, "3D и глубина", "Каждый глаз видит свой кадр, а метка стоит на настоящем расстоянии."),
    ];

    private readonly Session _session;
    private readonly StackPanel _list = new(), _extra = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _title = Ui.Label("", 22, true), _text = Ui.Label("", 15), _progress = Ui.Label("", 20, true, Ui.Accent), _result = Ui.Label("", 15, true);
    private readonly Button _confirm, _again, _next;
    private readonly Dictionary<CalibrationStep, CalibrationRecord> _done = [];
    private CancellationTokenSource _cancel = new();
    private TaskCompletionSource? _press;
    private CalibrationStep _step;
    private double _distance = 3;
    private int _film = -1;
    private bool _changed;
    /// <summary>3D включил мастер, а не человек: после мастера очки возвращаются в 2D.</summary>
    internal bool OwnStereo;

    public CalibrationWindow(Session session, CalibrationStep? initial = null)
    {
        _session = session;
        foreach (var r in session.Config.Glasses.Calibrated) _done[r.Step] = r;
        Title = "Калибровка — BeastSpace";
        (Width, Height, MinWidth, MinHeight) = (1040, 720, 820, 560);
        Background = Ui.Back;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _confirm = Ui.Button("Подтвердить (пробел)", Confirm, true);
        _again = Ui.Button("Повторить шаг", () => Begin(_step));
        _next = Ui.Button("Дальше →", () => { int i = Array.FindIndex(Steps, s => s.Step == _step); if (i + 1 < Steps.Length) Begin(Steps[i + 1].Step); else Close(); });
        foreach (var t in new[] { _text, _progress, _result }) t.Margin = new Thickness(0, 12, 0, 0);

        var body = new StackPanel();
        foreach (UIElement e in new UIElement[] { _title, _text, _progress, _result, _extra }) body.Children.Add(e);
        var buttons = Ui.Wrap(_confirm, _again, _next, Ui.Button("Закрыть", Close));
        var right = new DockPanel { Margin = new Thickness(20, 6, 6, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        right.Children.Add(buttons);
        right.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var root = new Grid { Margin = new Thickness(16) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(_list);
        Grid.SetColumn(right, 1);
        root.Children.Add(right);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) return;
            if (e.Key is Key.Space or Key.Enter) { Confirm(); e.Handled = true; }
        };
        _session.Gaze.Confirm = () => Dispatcher.BeginInvoke(Confirm);
        Closed += async (_, _) => await FinishAsync();
        Loaded += (_, _) => Begin(initial ?? Steps.Select(s => s.Step).FirstOrDefault(s => _done.GetValueOrDefault(s) is not { Good: true }));
    }

    // ───────────── Ход шага ─────────────

    internal string Result => _result.Text;
    internal async void Begin(CalibrationStep step)
    {
        _cancel.Cancel();
        if (_step == CalibrationStep.Depth && _session.Engine is { } current) current.Pattern = null;
        _cancel = new CancellationTokenSource();
        var cancel = _cancel.Token;
        _step = step;
        _press = null;
        _extra.Children.Clear();
        _progress.Text = _result.Text = "";
        _title.Text = Steps.First(s => s.Step == step).Title;
        ShowList();
        ShowButtons(false);
        try
        {
            if (!await ReadyAsync(step, cancel)) return;
            var flow = new CalibrationFlow(_session.Glasses!, this);
            Measured? result = step switch
            {
                CalibrationStep.Gyro => await flow.GyroAsync(cancel),
                CalibrationStep.Turn => await flow.TurnAsync(cancel),
                CalibrationStep.Level => await flow.LevelAsync(cancel),
                CalibrationStep.View => await ViewAsync(flow, cancel),
                CalibrationStep.Motion => await MotionAsync(cancel),
                _ => await DepthAsync(cancel),
            };
            if (cancel.IsCancellationRequested || result is not { } r) return;
            Log.Info($"Калибровка, {_title.Text}: {(r.Good ? "принято" : "не принято")}. {r.Text}");
            Finish(step, r);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Error("Калибровка", e);
            if (!cancel.IsCancellationRequested) Finish(step, new(0, false, e.Message));
        }
    }

    private void Finish(CalibrationStep step, Measured r)
    {
        // Неудачная попытка не отменяет прошлую удачную калибровку: значения-то остались прежними.
        if (r.Good || _done.GetValueOrDefault(step) is not { Good: true })
        {
            _done[step] = new(step, DateTime.Now, r.Good, r.Text);
            _session.Config.Glasses.Calibrated = [.. _done.Values];
            _changed = true;
        }
        _press = null;
        _extra.Children.Clear();
        _progress.Text = "";
        _title.Text = Steps.First(s => s.Step == step).Title;
        _text.Text = Steps.First(s => s.Step == step).Why;
        var verdict = !r.Good ? "Не принято" : step == CalibrationStep.Depth ? "Сохранено" : "Верно";
        _result.Text = $"{(r.Good ? "✓" : "✗")} {verdict}. {r.Text}";
        _result.Foreground = r.Good ? Good : Ui.Warn;
        if (_session.Engine is { Target: not null } engine) engine.ShowHint(HintImage.Draw($"{verdict}\n{Fold(r.Text)}"), 3600);
        ShowList();
        ShowButtons(false);
    }

    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0x4D, 0xD8, 0x7A));

    /// <summary>Есть ли всё нужное для шага; если нет, говорит, чего не хватает, и предлагает это сделать.</summary>
    private async Task<bool> ReadyAsync(CalibrationStep step, CancellationToken cancel)
    {
        if (_session.Glasses is null)
        {
            Say(_title.Text, _session.Config.Bridge.UseRemote ? "Очки к другому компьютеру не подключены или нет связи с ним. Проверьте страницу «Мост» и повторите шаг." : "Подключите Beast кабелем USB-C и повторите шаг.");
            return false;
        }
        if (step is CalibrationStep.Gyro) return true;
        if (_session.Engine is not { Target: not null })
        {
            Say(_title.Text, "Для этого шага картинка должна идти в очки.");
            _extra.Children.Add(Ui.Wrap(Ui.Button("▶ Начать вывод в очки", async () =>
            {
                IsEnabled = false;
                try { await _session.StartAsync(false); }
                catch (Exception e) { Log.Error("Калибровка: запуск вывода", e); _result.Text = e.Message; _result.Foreground = Ui.Warn; }
                finally { IsEnabled = true; }
                if (_session.Engine is { Target: not null }) Begin(step);
            }, true)));
            return false;
        }
        // Сквозь линзы надо видеть комнату: затемнение снимаем, а в конце возвращаем.
        if (_film < 0 && _session.Glasses is { } g && await g.GetAsync(VitureProtocol.GetFilm) is var film and >= 0)
        {
            _film = film;
            if (film > 0) await g.SetAsync(VitureProtocol.SetFilm, 0);
        }
        cancel.ThrowIfCancellationRequested();
        return true;
    }

    private async Task<Measured?> ViewAsync(CalibrationFlow flow, CancellationToken cancel)
    {
        ((ICalibrationStage)this).Show(PatternKind.Blank);
        Say("Поле зрения", "Выберите предмет с тонким вертикальным краем на высоте глаз: косяк, край шкафа, монитор. Измерьте расстояние от глаз до него рулеткой или шагами и подтвердите. Дальше трёх метров точность расстояния почти не важна.");
        _extra.Children.Add(new NumberRow("До предмета", 1, 15, 0.1, _distance, "м", v => _distance = v));
        await PressAsync(cancel);
        _extra.Children.Clear();
        var r = await flow.ViewAsync(_distance, cancel);
        if (!r.Good) return r;
        double fov = Math.Round(r.Value, 1), before = _session.Workspace.FovDiagonal;
        foreach (var w in _session.Config.Workspaces) w.FovDiagonal = fov;
        _session.UpdateScene();
        return r with { Text = $"Поле зрения {r.Text}{(Math.Abs(before - fov) < 0.05 ? "" : $" Раньше стояло {before:F1}°. Чтобы размер экранов остался чётким, нажмите «Экраны» → «Сделать все чёткими».")}" };
    }

    private async Task<Measured?> MotionAsync(CancellationToken cancel)
    {
        var w = _session.Workspace;
        ((ICalibrationStage)this).Show(PatternKind.Anchor);
        _session.Recenter();
        Say("Задержка", "Встаньте напротив вертикального края, подвигайтесь, чтобы зелёная линия легла на него (клавиша «Центр» ставит её прямо перед вами). Качайте головой влево-вправо примерно раз в секунду и следите за линией. Отстаёт от края вслед за головой — прибавьте упреждение, забегает вперёд — убавьте. Когда линия стоит на краю, подтвердите.");
        void Apply(Action<Workspace> set) { foreach (var space in _session.Config.Workspaces) set(space); _session.UpdateScene(); }
        _extra.Children.Add(Ui.Wrap(Ui.Button("Центр", _session.Recenter)));
        _extra.Children.Add(new NumberRow("Расстояние до края", 0.5, 10, 0.1, _distance, "м", v => { _distance = v; ((ICalibrationStage)this).Show(PatternKind.Anchor); }));
        _extra.Children.Add(new NumberRow("Упреждение движения", 0, 60, 1, w.PredictionMs, "мс", v => Apply(s => s.PredictionMs = v)));
        _extra.Children.Add(new NumberRow("Сглаживание дрожания", 0, 100, 1, w.Smoothing, "%", v => Apply(s => s.Smoothing = v)));
        await PressAsync(cancel);
        return new(w.PredictionMs, true, $"Упреждение {w.PredictionMs:F0} мс, сглаживание {w.Smoothing:F0} % — подобрано на глаз.");
    }

    private async Task<Measured?> DepthAsync(CancellationToken cancel)
    {
        var w = _session.Workspace;
        if (_session.Engine!.Stats is not { Stereo: true })
        {
            Say("3D и глубина", "Сейчас очки показывают обоим глазам одно и то же. Включите 3D: картинка на несколько секунд пропадёт, частота станет 60 Гц. Без 3D этот шаг можно пропустить.");
            _extra.Children.Add(Ui.Wrap(Ui.Button("Включить 3D в очках", async () =>
            {
                IsEnabled = false;
                try { OwnStereo = true; await _session.SetStereoAsync(true); }
                catch (Exception e) { Log.Error("Калибровка: 3D", e); }
                for (int i = 0; i < 60 && _session.Engine?.Stats is not { Stereo: true }; i++) await Task.Delay(250);
                if (cancel.IsCancellationRequested) return;
                IsEnabled = true;
                Begin(CalibrationStep.Depth);
            }, true)));
            return null;
        }
        ((ICalibrationStage)this).Show(PatternKind.Eyes);
        Say("Левый и правый глаз", "Закройте правый глаз. Какой квадрат видите левым?");
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _extra.Children.Add(Ui.Wrap(Ui.Button("Красный слева", () => answer.TrySetResult(0), true), Ui.Button("Зелёный справа", () => answer.TrySetResult(1)), Ui.Button("Оба сразу", () => answer.TrySetResult(2))));
        int seen = await answer.Task.WaitAsync(cancel);
        _extra.Children.Clear();
        if (seen == 2) return new(0, false, "Очки показывают обоим глазам одно и то же: режим 3D не включился. Выберите видеорежим «3D стерео» на странице «Очки» и повторите.");
        bool swap = w.SwapEyes ^ (seen == 1);
        double ipd = w.IpdMm;
        var engine = _session.Engine!;
        void Preview(double distance) => engine.Pattern = new(PatternKind.Depth, distance, ipd, swap);
        try
        {
            double near = 1.5, far = 3;
            Say("IPD · 1 из 2", "Введите PD для дали из рецепта. Если указаны два числа, сложите их. Это проверка виртуальной глубины, не измерение зрачков. Смотрите на вертикальный край прямо перед собой. Укажите расстояние от глаз до края. Если метка двоится или неприятно смотреть, остановитесь.");
            Preview(near);
            _extra.Children.Add(new NumberRow("До ближнего края", 1, 2, 0.05, near, "м", v => Preview(near = v)));
            _extra.Children.Add(new NumberRow("IPD для дали", 50, 80, 0.1, ipd, "мм", v => { ipd = v; Preview(near); }));
            _extra.Children.Add(Ui.Label("Подтвердите, только если зелёная линия продолжает край без двоения. До конца проверки можно закрыть окно без сохранения.", 13));
            await PressAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            _extra.Children.Clear();
            Say($"IPD {ipd:0.#} мм · 2 из 2", "Проверьте тот же параметр на другом крае в 2,5–6 м. Укажите фактическое расстояние. Если край и метка совпали, подтвердите для сохранения в текущем пространстве. Иначе повторите шаг или закройте окно.");
            Preview(far);
            _extra.Children.Add(new NumberRow("До дальнего края", 2.5, 6, 0.1, far, "м", v => Preview(far = v)));
            await PressAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if (_session.Engine != engine || engine.Stats is not { Stereo: true } || _session.Workspace != w)
                return new(0, false, "Вывод изменился. Повторите проверку.");
            (w.IpdMm, w.SwapEyes) = (ipd, swap);
            _session.UpdateScene();
            return new(ipd, true, $"IPD {ipd:0.#} мм, проверено визуально на {near:0.##} и {far:0.#} м. Пространство «{w.Name}».");
        }
        finally
        {
            if (!cancel.IsCancellationRequested) engine.Pattern = null;
        }
    }

    // ───────────── ICalibrationStage ─────────────

    public void Say(string title, string text)
    {
        _title.Text = title;
        _text.Text = text;
        if (_session.Engine is { Target: not null } engine) engine.ShowHint(HintImage.Draw($"{title}\n{Fold(text)}"), 3600);
    }

    public void Progress(string text) => _progress.Text = text;

    void ICalibrationStage.Show(PatternKind pattern)
    {
        if (_session.Engine is { Target: not null } engine) engine.Pattern = new(pattern, _distance);
    }

    public async Task PressAsync(CancellationToken cancel)
    {
        var press = _press = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowButtons(true);
        try { await press.Task.WaitAsync(cancel); }
        finally { if (ReferenceEquals(_press, press)) { _press = null; ShowButtons(false); } }
    }

    internal void Confirm()
    {
        if (_press is { } p) p.TrySetResult();
        else if (_next.IsVisible && _next.IsEnabled && _result.Text.StartsWith('✓')) _next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    /// <summary>Подсказка в очках узкая: длинный текст складывается в строки, лишнее остаётся только в окне.</summary>
    private static string Fold(string text)
    {
        var lines = new List<string> { "" };
        foreach (string word in text.Split(' '))
            if (lines[^1].Length + word.Length < 74) lines[^1] += (lines[^1].Length > 0 ? " " : "") + word;
            else lines.Add(word);
        if (lines.Count > 5) { lines.RemoveRange(5, lines.Count - 5); lines[^1] += " …"; }
        return string.Join('\n', lines);
    }

    // ───────────── Вид ─────────────

    private void ShowButtons(bool waiting)
    {
        _confirm.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _next.Content = _step == Steps[^1].Step ? "Готово" : waiting || _result.Text.Length == 0 ? "Пропустить →" : "Дальше →";
    }

    private void ShowList()
    {
        _list.Children.Clear();
        foreach (var (step, title, why) in Steps)
        {
            var done = _done.GetValueOrDefault(step);
            var text = new StackPanel();
            text.Children.Add(Ui.Label($"{(done is null ? "○" : done.Good ? "✓" : "✗")}  {title}", 15, true, done is null ? Ui.Text : done.Good ? Good : Ui.Warn));
            text.Children.Add(Ui.Label(done is null ? why : $"{done.When:dd.MM HH:mm} · {done.Text}", 12, color: Ui.Muted));
            var row = new Border { Child = text, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(8), Background = step == _step ? Ui.Card : Brushes.Transparent, BorderBrush = step == _step ? Ui.Accent : Ui.Line, BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
            row.MouseLeftButtonUp += (_, _) => Begin(step);
            _list.Children.Add(row);
        }
    }

    private async Task FinishAsync()
    {
        _cancel.Cancel();
        _session.Gaze.Confirm = null;
        if (_session.Engine is { } engine) { engine.Pattern = null; engine.ClearHint(); }
        if (_changed) _session.SaveConfig();
        if (OwnStereo && VitureProtocol.IsStereoMode(_session.Config.Glasses.VideoMode) == true)
        {
            // Иначе очки остались бы на 60 Гц и после перезапуска, а мастер об этом уже не напомнит.
            try { await _session.SetStereoAsync(false); }
            catch (Exception e) { Log.Error("Калибровка: возврат в 2D", e); }
        }
        if (_film > 0 && _session.Glasses is { } g) await g.SetAsync(VitureProtocol.SetFilm, (byte)_film);
    }
}
