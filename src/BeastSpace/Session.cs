using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using BeastSpace.Rendering;

namespace BeastSpace;

/// <summary>Связывает настройки, драйвер мониторов, очки и рендер. Публичные методы вызываются из потока интерфейса.</summary>
public sealed partial class Session : IDisposable, IBridgeOwner
{
    public static readonly string ConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeastSpace", "config.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<DisplayInfo> _displays = [];
    private bool _monitors;
    private int _missing;
    private DateTime _arrangeAt = DateTime.MaxValue;
    private bool _wantGlasses;
    private (int Dof, int Mode)? _saved;
    private POINT _lastCursor;
    private bool _hasCursor;
    private string? _cursorGaze;
    private DateTime _gazeSince;

    public AppConfig Config { get; }
    public GlassesLink? Glasses { get; private set; }
    /// <summary>Связь с компьютером, к которому подключены очки.</summary>
    public BridgeClient? Bridge { get; private set; }
    /// <summary>Приём просьб от других компьютеров; null, если этот компьютер скрыт.</summary>
    public BridgeHost? Host { get; private set; }
    /// <summary>Другие компьютеры сети, где запущен BeastSpace.</summary>
    public Discovery? Network { get; private set; }
    /// <summary>Спрашивает человека, отдать ли очки незнакомому компьютеру.</summary>
    public Func<PairRequest, CancellationToken, Task<bool>>? Confirm { get; set; }
    /// <summary>Настройки изменились не из окна: их пора сохранить. Вызывается из любого потока.</summary>
    public event Action? SettingsChanged;
    /// <summary>Во сколько раз мониторы сейчас плотнее пикселей очков.</summary>
    public double Density { get; private set; } = 1;
    /// <summary>Неподвижная голова для проверки картинки.</summary>
    internal HeadPose? TestPose { get; set; }
    public string BridgeError { get; private set; } = "";
    private DateTime _bridgeRetry;
    public RenderEngine? Engine { get; private set; }
    public bool Active { get; private set; }
    public string Status { get; private set; } = "Готово к запуску";
    /// <summary>Вызывается из любого потока.</summary>
    public event Action? Changed;
    public event Action<ushort, int>? GlassesReported;

    public GazeControl Gaze { get; }

    public Session(AppConfig config)
    {
        Config = config;
        Gaze = new GazeControl(this);
        GlassesReported += Gaze.OnReport;
        // Прошлый запуск мог оборваться, пока колонки были выключены.
        if (config.Audio.MutedDevice is { Length: > 0 } silent) _ = Task.Run(() => AudioRouter.Restore(silent, Muted));
    }

    public Workspace Workspace => Config.Active;
    public static List<DisplayInfo> Displays() => DisplayManager.GetDisplays();

    /// <summary>Можно начинать вывод: если очки на другом компьютере, он уже виден в сети.</summary>
    public bool ReadyToStart => !Config.Bridge.UseRemote || Network?.Devices.Any(d => d.Id == Config.Bridge.Current?.Id) == true;
    public DisplayInfo? GlassesDisplay() => Config.Bridge.UseRemote ? Bridge?.Display : DisplayManager.FindGlasses(Displays(), Config.OutputDisplay);

    /// <summary>Создаёт виртуальные мониторы и открывает вывод: в очки или в окно предпросмотра.</summary>
    public async Task StartAsync(bool preview)
    {
        await _gate.WaitAsync();
        try
        {
            if (Host is { Client: not null } host)
            {
                if (host.Viewer is not null) throw new InvalidOperationException("Очками сейчас пользуется другой компьютер. Чтобы работать здесь, нажмите «Забрать очки» на странице «Мост».");
                // Тот компьютер подключился сам и ничего не показывает: очки нужнее там, где нажали «В очки».
                if (!preview) { Log.Info("Мост: другой компьютер ничего не показывал, очки остаются здесь."); host.Release(); }
            }
            DisplayManager.Modes.Forget();
            await StopCoreAsync(keepMonitors: true);
            if (!preview && Config.Bridge.UseRemote) await ConnectBridgeAsync(force: true);
            _wantGlasses = !preview;
            Active = true;
            if (!preview)
            {
                SetStatus("Подключаю очки…");
                await PrepareGlassesAsync();
                // Без дисплея очков мониторы не создаём: Windows переложила бы на них окна, а видеть их негде.
                if (await FindGlassesDisplayAsync() is null)
                {
                    SetStatus("Дисплей очков не найден. Подключите очки: вывод начнётся сам.");
                    return;
                }
            }
            SetStatus("Создаю виртуальные мониторы… В первый раз это занимает до минуты.");
            await ApplyMonitorsCoreAsync();
            if (preview) StartEngine(null);
            else if (await WaitForGlassesDisplayAsync() is { } display) StartEngine(display);
            else SetStatus("Дисплей очков не найден. Подключите очки: вывод начнётся сам.");
        }
        catch
        {
            await StopCoreAsync(keepMonitors: false);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await StopCoreAsync(Config.KeepVirtualMonitors); SetStatus("Остановлено"); }
        finally { _gate.Release(); }
    }

    /// <summary>Пересоздаёт мониторы после смены разрешения, частоты или их числа.</summary>
    public async Task ApplyMonitorsAsync()
    {
        if (!Active) return;
        await _gate.WaitAsync();
        try
        {
            SetStatus("Перестраиваю мониторы…");
            await ApplyMonitorsCoreAsync();
            if (Engine is { } e) SetStatus(Running(e.Target)); else SetStatus("Мониторы готовы");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Передаёт рендеру новые положения и параметры изображения. Дёшево, можно вызывать на каждое движение ползунка.</summary>
    public void UpdateScene() => Engine?.SetScene(BuildScene(Engine.Target, _displays));

    /// <summary>Новый центр там, куда человек смотрит. Из потока интерфейса.</summary>
    public void Recenter()
    {
        Gaze.LetGo();
        Engine?.Recenter();
    }

    /// <summary>Все экраны снова в пространстве, ровными рядами, первый — прямо перед глазами. Возвращает прежнюю расстановку для отмены.</summary>
    public (List<ScreenConfig> Screens, FollowMode Follow) RestorePlaces()
    {
        Gaze.LetGo();
        var ws = Workspace;
        var before = (ws.Screens.Select(s => s.Clone()).ToList(), ws.Follow);
        ws.Follow = FollowMode.Anchored;
        SpaceLayout.Restore(ws.Screens, ws.Surface, ws.FovDiagonal);
        UpdateScene();
        RequestArrange();
        Engine?.Recenter();
        Log.Info("Экраны возвращены на места.");
        return before;
    }

    private readonly Lock _wearGate = new();
    private WearWatch _worn = new();
    private long _checkedAt;
    private int _checking;

    /// <summary>Раз в пять секунд во время вывода: встроенный 3DoF очков выключен, а центр взят на голове, а не на столе.</summary>
    private void WatchGlasses()
    {
        if (Engine?.Target is null || Glasses is not { } g || Stopwatch.GetElapsedTime(_checkedAt).TotalSeconds < 5 || Interlocked.Exchange(ref _checking, 1) == 1) return;
        _checkedAt = Stopwatch.GetTimestamp();
        _ = Task.Run(async () =>
        {
            try
            {
                await g.HoldDofOffAsync();
                int worn = await g.GetAsync(VitureProtocol.GetWear);
                if (worn >= 0) OnWorn(worn == 1);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Log.Error("Проверка очков", e); }
            finally { Volatile.Write(ref _checking, 0); }
        });
    }

    private void OnWorn(bool worn)
    {
        if (!worn && Gaze.Mode != GazeMode.Off) Gaze.Stop();
        lock (_wearGate) if (!_worn.Update(worn, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency)) return;
        Log.Info("Очки надели, беру новый центр.");
        // Сразу после надевания голова и очки ещё движутся.
        _ = Task.Delay(1200).ContinueWith(_ => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { if (Engine is { Pattern: null }) Recenter(); }), TaskScheduler.Default);
    }

    /// <summary>Строка для разбора жалоб: где стоят экраны и что с ними делают настройки.</summary>
    private void LogPlaces()
    {
        var ws = Workspace;
        var a = Glasses?.Adjustment ?? SensorAdjustment.None;
        Log.Info($"Экраны: {string.Join("; ", ws.Screens.Where(s => s.Enabled).Select((s, i) => $"{i + 1} {s.Source} {s.Yaw:F0}/{s.Pitch:F0}{(s.Roll != 0 || s.TiltX != 0 || s.TiltY != 0 ? $" наклон {s.Roll:F0}/{s.TiltX:F0}/{s.TiltY:F0}" : "")}{(s.HeadLocked ? " ПЕРЕД ГЛАЗАМИ" : "")}"))}. Слежение {ws.Follow}, поправки ×{a.YawScale:F4} {a.RollDeg:F1}°.");
    }

    /// <summary>Экраны переставили: через секунду покоя рабочий стол Windows повторит новую расстановку.</summary>
    public void RequestArrange() => _arrangeAt = DateTime.UtcNow.AddSeconds(1);

    /// <summary>Раз в секунду: подключение и отключение очков, их дисплея и захватываемых окон.</summary>
    private long _driftLogged;
    /// <summary>
    /// Раз в пять минут пишет в журнал калибровку гироскопа и сохраняет её: по этим строкам видно, отчего уходят экраны,
    /// а следующий запуск начинает не с нуля, даже если программу закрыли принудительно.
    /// </summary>
    private void WatchDrift()
    {
        if (Glasses is not { ImuRunning: true } g || _driftLogged != 0 && Stopwatch.GetElapsedTime(_driftLogged).TotalMinutes < 5) return;
        _driftLogged = Stopwatch.GetTimestamp();
        const float deg = 180 / MathF.PI;
        var b = g.GyroBias * deg;
        string own = "";
        if (g is GlassesDevice d)
        {
            var (min, max) = d.TakeMagnetic();
            own = $", возможная ошибка {d.Calibration.Error * deg * 60:F1}°/мин, поправка на градус {d.Calibration.PerDegree.Length() * deg:F4} °/с, магнитометр от {min:F1} до {max:F1}";
            if (d.BiasReady) SettingsChanged?.Invoke();
        }
        Log.Info($"Гироскоп: {g.Temperature:F1} °C, смещение {b.X:F3} {b.Y:F3} {b.Z:F3} °/с, эталон {(g.BiasReady ? "есть" : "не снят")}{own}.");
    }

    public async Task TickAsync()
    {
        WatchDrift();
        WatchGlasses();
        SendRemote();
        if (Glasses is HidGlasses hid) _ = hid.ReviveImuAsync();
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            if (Config.Bridge.UseRemote) await ConnectBridgeAsync(force: false);
            else DropBridge();
            if (Glasses is null && !Config.Bridge.UseRemote)
            {
                var (saved, adjustment) = (Config.Glasses.Calibration, Config.Glasses.Adjustment);
                Glasses = await Task.Run(() => (GlassesLink?)GlassesDevice.TryOpen(saved, adjustment));
                if (Glasses is not null)
                {
                    var opened = Glasses;
                    opened.Disconnected += () => { if (ReferenceEquals(Glasses, opened)) { Glasses = null; opened.Dispose(); } Changed?.Invoke(); };
                    if (opened is HidGlasses own) own.Adjusted += () => { Config.Glasses.Adjustment = own.Adjustment!.Value; SettingsChanged?.Invoke(); };
                    opened.Reported += OnReported;
                    opened.Sent += (id, value) => Gaze.OnSent(opened, id, value);
                    await opened.StartImuAsync(Config.Glasses.ImuRateCode);
                    Network?.Announce();
                    Changed?.Invoke();
                }
            }
            if (!Active) return;
            LogFrameRate();
            var displays = await Task.Run(Displays);
            // Windows переименовала, добавила или передвинула дисплеи: сцена не должна ссылаться на старые имена.
            if (!displays.SequenceEqual(_displays)) { _displays = displays; UpdateScene(); }
            if (_wantGlasses)
            {
                var display = Config.Bridge.UseRemote ? Bridge?.Display : DisplayManager.FindGlasses(displays, Config.OutputDisplay);
                // При перестройке раскладки дисплей на мгновение пропадает из списка.
                if (display is not null) _missing = 0;
                else if (Engine is not null && Bridge is null && ++_missing < 3) return;
                var target = Engine?.Target;
                if (target is not null && display is not null && (target.X, target.Y, target.DeviceName) != (display.X, display.Y, display.DeviceName) && Same(target, display)) Engine!.MoveTo(target = display);
                bool moved = target is not null && display is not null && !Same(target, display);
                if (Engine is not null && (display is null || moved))
                {
                    CloseEngine();
                    if (display is null) SetStatus("Очки отключены. Жду подключения…");
                }
                if (Engine is null && display is not null)
                {
                    // После переподключения очки могли вернуться к встроенному слежению.
                    if (Glasses is { } g) await g.SetAsync(VitureProtocol.SetDof, 0);
                    // Очков не было при запуске: мониторы ещё не созданы.
                    if (!_monitors)
                    {
                        try { await ApplyMonitorsCoreAsync(); }
                        catch { await StopCoreAsync(keepMonitors: false); throw; }
                        display = GlassesDisplay();
                    }
                    // После смены 2D и 3D Windows может оставить дисплею старое разрешение.
                    if (display is not null && Bridge is null && await Task.Run(() => DisplayManager.UseBestMode(display))) return;
                    if (display is not null) StartEngine(display);
                }
            }
            if (Workspace.Screens.Any(s => s is { Enabled: true, Source: ScreenSource.Window })) UpdateScene();
            if (DateTime.UtcNow > _arrangeAt && !Gaze.Grabbing) await ArrangeAsync(displays);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Log.Error("Проверка состояния", e); }
        finally { _gate.Release(); }
    }

    private void OnReported(ushort id, int value)
    {
        if (id == VitureProtocol.ReportWear && Engine?.Target is not null) OnWorn(value == 1);
        GlassesReported?.Invoke(id, value);
    }

    private DateTime _rateAt;
    private int _slow;
    private long _stalls;
    private Dictionary<string, double> _densities = [];

    /// <summary>Раз в полминуты: по этим строкам видно, где теряются кадры, если картинка дёргается.</summary>
    private void LogFrameRate()
    {
        if (Engine?.Stats is not { } s) return;
        // Тот компьютер не успевает распаковывать плотный кадр: плавность важнее, возвращаем обычный.
        _slow = Bridge is { Detail: > 1 } && s.LinkMs > 28 ? _slow + 1 : 0;
        if (_slow >= 6)
        {
            _slow = 0;
            Config.Bridge.Detail = 1;
            SettingsChanged?.Invoke();
            Log.Warn($"Мост: задержка {s.LinkMs:F0} мс, перехожу на обычную чёткость кадра.");
            CloseEngine();
            return;
        }
        if (DateTime.UtcNow < _rateAt) return;
        _rateAt = DateTime.UtcNow.AddSeconds(30);
        string bridge = "";
        if (Bridge is { State: { } state } link)
        {
            // Счётчик на том компьютере начинается заново с каждым показом.
            long late = state.Stalls >= _stalls ? state.Stalls - _stalls : state.Stalls;
            _stalls = state.Stalls;
            bridge = $", в очках {state.Fps:F0} кадр/с, опозданий {late}, мост {s.LinkMs:F0} мс, худший кадр {link.TakeWorstMs():F0} мс";
        }
        Log.Info($"Кадры: нарисовано {s.DrawnFps:F0}/с, {s.CpuMs:F1} мс{bridge}. Захват за всё время: {s.Captures}.");
    }

    private static bool Same(DisplayInfo a, DisplayInfo b) =>
        // Имя очков может смениться вместе с остальными, когда добавляются мониторы: сами очки те же.
        (a.DeviceName == b.DeviceName || a.IsGlasses && b.IsGlasses) && (a.Width, a.Height, a.Hz) == (b.Width, b.Height, b.Hz);

    private async Task ArrangeAsync(List<DisplayInfo> displays)
    {
        _arrangeAt = DateTime.MaxValue;
        if (!Config.ArrangeDesktop || !_monitors) return;
        // Разрешения берутся те, что стоят сейчас: экран могли отодвинуть, а мониторы перестраиваются только кнопкой.
        var places = DesktopPlan.Build(Workspace.Dense(_densities), displays, LocalGlasses(displays), true);
        // Режимы меняет только кнопка «Применить»: здесь одни места.
        if (places.Any(p => displays.FirstOrDefault(d => d.DeviceName == p.Device) is not { } d || (d.Width, d.Height) != (p.Width, p.Height)) || DisplayManager.IsArranged(places)) return;
        Engine?.Hold(true);
        try { await Task.Run(() => DisplayManager.Arrange(places)); }
        finally { Engine?.Hold(false); }
    }

    /// <summary>Имя дисплея очков на этом компьютере, даже если вывод ещё не начат.</summary>
    private string? LocalGlasses(IEnumerable<DisplayInfo> displays) => DisplayManager.FindGlasses(displays, Config.OutputDisplay)?.DeviceName;

    /// <summary>Настоящие экраны этого компьютера для раскладок.</summary>
    public IReadOnlyList<ScreenConfig> HostScreens()
    {
        if (!Config.ShowHostScreens) return [];
        var displays = Displays();
        return DesktopPlan.HostScreens(displays, LocalGlasses(displays));
    }

    private async Task ConnectBridgeAsync(bool force)
    {
        if (Bridge is { Closed: true }) DropBridge();
        if (TakeArrived() is { } early) UseLink(early);
        if (Bridge is null)
        {
            if (!force && DateTime.UtcNow < _bridgeRetry) return;
            if (Config.Bridge.Current is not { } peer)
            {
                BridgeError = "Выберите компьютер с очками на странице «Мост».";
                if (force) throw new InvalidOperationException(BridgeError);
                return;
            }
            // Очки могли быть открыты здесь раньше: теперь источник другой.
            if (Glasses is GlassesDevice local) { Glasses = null; local.Dispose(); }
            try
            {
                // Виден в сети — берём свежий адрес: после перезагрузки роутер мог выдать другой.
                var device = Network?.Devices.FirstOrDefault(d => peer.Id.Length > 0 ? d.Id == peer.Id : d.Addresses.Contains(peer.Address));
                if (!peer.CallsBack || !CanCallBack(device))
                    try { await DialAsync(peer, device, force); }
                    catch (BridgeUnreachableException) when (CanCallBack(device)) { }
                    catch (BridgeUnreachableException e) when (device is not null) { throw new IOException($"{e.Message} {WhyNoCallBack(device)}", e); }
                if (Bridge is null)
                {
                    if (!force)
                    {
                        // Ждать здесь незачем: когда тот компьютер подключится, связь подхватит следующая проверка.
                        if (_wish is null) Ask(new(device!.Id, false, null, CancellationToken.None));
                        BridgeError = "Жду, когда подключится компьютер с очками…";
                        _bridgeRetry = DateTime.UtcNow.AddSeconds(5);
                        return;
                    }
                    await CallBackAsync(device!.Id);
                }
                BridgeError = "";
            }
            catch (Exception e) when (BridgeConnection.IsLinkError(e))
            {
                if (BridgeError != e.Message) Log.Warn($"Мост: {e.Message}");
                BridgeError = e.Message;
                // Незнакомых и занятых без человека не переубедить: спрашиваем реже.
                _bridgeRetry = DateTime.UtcNow.AddSeconds(e is BridgeRefusedException { Answer: BridgeAnswer.Unknown } ? 60 : 5);
                Changed?.Invoke();
                if (force) throw new InvalidOperationException(e.Message, e);
                return;
            }
        }
        for (int i = 0; i < 30 && Bridge is { State: null, Closed: false }; i++) await Task.Delay(50);
        if (Bridge is null) return;
        var g = Bridge.Glasses;
        if (ReferenceEquals(g, Glasses)) return;
        Glasses = g;
        if (g is not null)
        {
            g.Disconnected += () => { if (ReferenceEquals(Glasses, g)) Glasses = null; Changed?.Invoke(); };
            g.Reported += OnReported;
            g.Sent += (id, value) => Gaze.OnSent(g, id, value);
            if (!g.ImuRunning) await g.StartImuAsync(Config.Glasses.ImuRateCode);
        }
        Changed?.Invoke();
    }

    private async Task DialAsync(BridgePeer peer, BridgeDevice? device, bool force)
    {
        IReadOnlyList<string> addresses = device is null ? [peer.Address] : [.. device.Addresses.Append(peer.Address).Distinct().Take(3)];
        var before = (peer.Id, peer.Name, peer.Address, peer.Port);
        var client = await BridgeClient.ConnectAsync(peer, addresses, device?.Port ?? peer.Port, Me(force ? BridgeRequest.Take : BridgeRequest.Connect), Config.Bridge.BitrateMbps);
        SetBridge(client);
        if (before != (peer.Id, peer.Name, peer.Address, peer.Port)) SettingsChanged?.Invoke();
    }

    private void SetBridge(BridgeClient client)
    {
        DropBridge();
        Bridge = client;
        client.Changed += () => { if (client.Closed) ReleaseRemote(); Changed?.Invoke(); };
        AttachRemote(client);
        BridgeError = "";
        Ask(null);
    }

    // ───────────── Мост, который открывает компьютер с очками ─────────────

    private static readonly Version CallBackSince = new(0, 6);
    private readonly Lock _arrivalGate = new();
    private volatile BridgeWish? _wish;
    private BridgeConnection? _arrived;
    private volatile TaskCompletionSource _arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (Action<string> Show, CancellationToken Cancel)? _digits;
    private volatile bool _digitsShown;

    /// <summary>Сможет ли тот компьютер подключиться сюда сам.</summary>
    private bool CanCallBack(BridgeDevice? device) => device is not null && Host is not null && Version.TryParse(device.Version, out var v) && v >= CallBackSince;

    private string WhyNoCallBack(BridgeDevice device) => Host is null
        ? "Включите здесь «Показывать этот компьютер другим»: тогда тот компьютер сможет подключиться сам."
        : CanCallBack(device) ? "" : $"Обновите там BeastSpace до версии {CallBackSince}: новая версия подключается сама, и запрет ей не мешает.";

    private void Ask(BridgeWish? wish)
    {
        _wish = wish;
        Network?.Call(wish?.Id);
    }

    private BridgeConnection? TakeArrived()
    {
        lock (_arrivalGate) { var link = _arrived; _arrived = null; return link; }
    }

    private void UseLink(BridgeConnection link) => SetBridge(BridgeClient.Accept(link, Config.Bridge.BitrateMbps));

    /// <summary>Просит компьютер с очками подключиться сюда и ждёт его.</summary>
    private async Task CallBackAsync(string id)
    {
        var digits = _digits;
        _digitsShown = false;
        _arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Ask(new(id, true, digits is { } d ? text => { _digitsShown = true; d.Show(text); } : null, digits?.Cancel ?? CancellationToken.None));
        try
        {
            for (int i = 0; ; i++)
            {
                try { await _arrival.Task.WaitAsync(TimeSpan.FromSeconds(20), digits?.Cancel ?? CancellationToken.None); break; }
                // Человек у того компьютера ещё сверяет цифры.
                catch (TimeoutException) when (_digitsShown && i < 5) { }
                catch (TimeoutException) { throw new IOException("Компьютер с очками виден в сети, но не подключился. Проверьте, что программа на нём открыта, и попробуйте ещё раз."); }
            }
            if (TakeArrived() is { } link) UseLink(link);
        }
        finally { Ask(null); }
    }

    BridgeWish? IBridgeOwner.WishFor(string id) => _wish is { } w && w.Id == id ? w : null;

    bool IBridgeOwner.CanReceive => Config.Bridge.UseRemote || !Active && Glasses is not GlassesDevice;

    void IBridgeOwner.Received(BridgePeer peer, BridgeConnection link)
    {
        lock (_arrivalGate) { _arrived?.Dispose(); _arrived = link; }
        Log.Info($"Мост: компьютер с очками {link.Remote} подключился сам.");
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            Config.Bridge.Select(peer);
            Config.Bridge.UseRemote = true;
            _arrival.TrySetResult();
            SettingsChanged?.Invoke();
            Changed?.Invoke();
        });
    }

    void IBridgeOwner.Refused(string id, BridgeAnswer answer)
    {
        if (_wish is not { } wish || wish.Id != id) return;
        var error = new BridgeRefusedException(answer);
        if (wish.Take) { _arrival.TrySetException(error); return; }
        Ask(null);
        BridgeError = error.Message;
        _bridgeRetry = DateTime.UtcNow.AddSeconds(answer == BridgeAnswer.Unknown ? 60 : 15);
        Changed?.Invoke();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _callPause = new();
    private int _offering;

    /// <summary>Другой компьютер просит здешние очки, а сам подключиться не может: подключаемся к нему.</summary>
    private void OnCalled(BridgeDevice device)
    {
        if (Host is not { } host || host.ClientId == device.Id || _callPause.TryGetValue(device.Id, out var until) && DateTime.UtcNow < until) return;
        if (Interlocked.Exchange(ref _offering, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await host.OfferAsync(device, false, null, CancellationToken.None); }
            catch (Exception e) when (BridgeConnection.IsLinkError(e))
            {
                Log.Warn($"Мост: просьба от {device.Addresses.FirstOrDefault()}: {e.Message}");
                // Просьба повторяется каждые три секунды, а причина отказа так быстро не проходит.
                _callPause[device.Id] = DateTime.UtcNow.AddSeconds(8);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Log.Error("Мост: просьба", e); _callPause[device.Id] = DateTime.UtcNow.AddSeconds(30); }
            finally { Volatile.Write(ref _offering, 0); }
        });
    }

    /// <summary>Отдаёт очки этого компьютера другому.</summary>
    public async Task GiveToAsync(BridgeDevice device, Action<string> digits, CancellationToken cancel)
    {
        if (Host is not { } host) throw new InvalidOperationException("Включите «Показывать этот компьютер другим»: без этого отдать очки нельзя.");
        if (!Version.TryParse(device.Version, out var v) || v < CallBackSince) throw new InvalidOperationException($"Обновите BeastSpace на том компьютере до версии {CallBackSince}.");
        if (Interlocked.Exchange(ref _offering, 1) == 1) throw new InvalidOperationException("Подключение уже идёт.");
        try { await Task.Run(() => host.OfferAsync(device, true, digits, cancel), CancellationToken.None); }
        finally { Volatile.Write(ref _offering, 0); }
    }

    private void DropBridge()
    {
        if (Bridge is null) return;
        // Вывод привязан к этому соединению: новое потребует нового.
        if (Engine?.Target?.DeviceName.StartsWith(BridgeClient.DisplayPrefix) == true) CloseEngine();
        Bridge.Dispose();
        Bridge = null;
        ReleaseRemote();
        if (Glasses is RemoteGlasses) Glasses = null;
        Changed?.Invoke();
    }

    /// <summary>Включает поиск компьютеров и, если этот не скрыт, приём просьб от них.</summary>
    public async Task StartNetworkAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                Firewall.Allow();
                if (Network is null) Firewall.Allow();
                Network ??= new Discovery(Beacon);
                if (Config.Bridge.Visible) OpenHost();
            });
            Network!.Changed += () => Changed?.Invoke();
            Network.Called += OnCalled;
        }
        finally { _gate.Release(); Changed?.Invoke(); }
        SettingsChanged?.Invoke();
    }

    private BridgeHello Me(BridgeRequest request) => new(request, Config.Bridge.Id, BridgeHost.DisplayName(Config.Bridge));

    private BridgeBeacon Beacon() => new(BridgeBeacon.AppName, BridgeConfig.Protocol, Config.Bridge.Id, BridgeHost.DisplayName(Config.Bridge), Updater.Current.ToString(3), Host?.Port ?? 0,
        Glasses is GlassesDevice, Active && _wantGlasses || Config.Bridge.UseRemote || Host?.Client is not null, IsLaptop, false);

    private static readonly bool IsLaptop = GetSystemPowerStatus(out var power) && (power.BatteryFlag & 128) == 0;

    /// <summary>Берёт очки у компьютера из списка. С незнакомым сначала знакомится: там появится вопрос.</summary>
    /// <param name="digits">Цифры, которые человек сверяет на двух экранах.</param>
    public async Task ConnectToAsync(BridgeDevice device, Action<string> digits, CancellationToken cancel)
    {
        var c = Config.Bridge;
        _digits = (digits, cancel);
        try
        {
            var peer = c.Known.FirstOrDefault(p => p.Id == device.Id) ?? c.Known.FirstOrDefault(p => p.Id.Length == 0 && device.Addresses.Contains(p.Address));
            if (peer is not null)
            {
                c.Select(peer);
                try { await UseRemoteAsync(true); return; }
                // Там нас забыли: знакомимся заново.
                catch (InvalidOperationException e) when (e.InnerException is BridgeRefusedException { Answer: BridgeAnswer.Unknown }) { await UseRemoteAsync(false); }
            }
            try
            {
                peer = await BridgeConnection.PairAsync(device.Addresses, device.Port, Me(BridgeRequest.Pair), digits, cancel);
                c.Select(peer);
                SettingsChanged?.Invoke();
                await UseRemoteAsync(true);
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException || e is OperationCanceledException && !cancel.IsCancellationRequested)
            {
                if (!CanCallBack(device)) throw new InvalidOperationException($"{await Task.Run(() => BridgeClient.Explain(device.Addresses, e))} {WhyNoCallBack(device)}", e);
                // Входящие там закрыты: пусть подключится сам, знакомство пройдёт по тому же соединению.
                await UseRemoteAsync(false);
                await _gate.WaitAsync();
                try { Host?.Release(); await CallBackAsync(device.Id); }
                finally { _gate.Release(); Changed?.Invoke(); }
            }
        }
        finally { _digits = null; }
    }

    /// <summary>Подключение по коду, если компьютеры не видят друг друга.</summary>
    public Task ConnectToAsync(BridgeCode code)
    {
        Config.Bridge.Select(code.ToPeer());
        return UseRemoteAsync(true);
    }

    /// <summary>Переключает источник очков: этот компьютер или выбранный другой.</summary>
    public async Task UseRemoteAsync(bool remote)
    {
        await StopAsync();
        await _gate.WaitAsync();
        try
        {
            Config.Bridge.UseRemote = remote;
            BridgeError = "";
            DropBridge();
            Ask(null);
            TakeArrived()?.Dispose();
            if (remote) { Host?.Release(); await ConnectBridgeAsync(force: true); }
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    /// <summary>Показывает этот компьютер другим или прячет его.</summary>
    public async Task SetVisibleAsync(bool visible)
    {
        await _gate.WaitAsync();
        try
        {
            Config.Bridge.Visible = visible;
            await Task.Run(() => { if (visible) OpenHost(); else { var h = Host; Host = null; h?.Dispose(); } });
        }
        finally { _gate.Release(); Network?.Announce(); Changed?.Invoke(); }
    }

    private void OpenHost()
    {
        if (Host is not null) return;
        Host = new BridgeHost(Config.Bridge, this, () => Glasses as GlassesDevice, new WindowsHost(() =>
        {
            if (DisplayManager.FindGlasses(Displays(), Config.OutputDisplay) is not { } d) return null;
            if (d.CloneCount > 1) { DisplayManager.ExtendDesktop(); return null; }
            return DisplayManager.UseBestMode(d) ? null : d;
        }));
        Host.Changed += () => { Network?.Announce(); Changed?.Invoke(); };
        Network?.Announce();
    }

    Task<bool> IBridgeOwner.ConfirmAsync(PairRequest request, CancellationToken cancel) => Confirm?.Invoke(request, cancel) ?? Task.FromResult(false);

    void IBridgeOwner.SettingsChanged() => SettingsChanged?.Invoke();

    // Просьба приходит из сетевого потока, а состоянием программы распоряжается поток интерфейса.
    Task<bool> IBridgeOwner.GiveGlassesAsync(bool insist) => System.Windows.Application.Current.Dispatcher.InvokeAsync(() => GiveGlassesAsync(insist)).Task.Unwrap();

    private async Task<bool> GiveGlassesAsync(bool insist)
    {
        if (!Active && !Config.Bridge.UseRemote) return true;
        if (!insist) return false;
        // Пользователь за другим компьютером выбрал этот: свой вывод в очки уступает.
        Log.Info("Мост: очки забирает другой компьютер, здесь вывод остановлен.");
        await StopAsync();
        await _gate.WaitAsync();
        try { Config.Bridge.UseRemote = false; DropBridge(); }
        finally { _gate.Release(); }
        SettingsChanged?.Invoke();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Каждые 50 мс: держит курсор вне экрана очков и при желании ведёт его за взглядом.</summary>
    public void TickCursor()
    {
        if (Engine is null || !GetCursorPos(out var p)) return;
        if (Config.KeepCursorOffGlasses && Engine.Target is { } g && p.X >= g.X && p.X < g.X + g.Width && p.Y >= g.Y && p.Y < g.Y + g.Height)
        {
            if (_hasCursor) SetCursorPos(_lastCursor.X, _lastCursor.Y);
            else if (Displays().FirstOrDefault(d => d.DeviceName != g.DeviceName) is { } d) SetCursorPos(d.X + d.Width / 2, d.Y + d.Height / 2);
        }
        else { _lastCursor = p; _hasCursor = true; }

        Gaze.KeepTouch();
        if (!Config.CursorFollowsGaze || Gaze.Mode == GazeMode.Cursor) return;
        string? gaze = Engine.Stats?.GazeScreenId;
        if (gaze != _cursorGaze) { _cursorGaze = gaze; _gazeSince = DateTime.UtcNow; return; }
        if (gaze is null || _gazeSince == default || DateTime.UtcNow - _gazeSince < TimeSpan.FromMilliseconds(400) || GetAsyncKeyState(1) < 0) return;
        _gazeSince = default;
        CursorToGaze(onlyIfElsewhere: true);
    }

    /// <summary>Ставит курсор в точку взгляда. false — взгляд не на мониторе.</summary>
    public bool CursorToGaze(bool onlyIfElsewhere = false)
    {
        if (Engine?.Gaze is not { Area: { } d } gaze) return false;
        if (onlyIfElsewhere && GetCursorPos(out var p) && p.X >= d.X && p.X < d.X + d.Width && p.Y >= d.Y && p.Y < d.Y + d.Height) return true;
        return SetCursorPos(d.X + (int)(gaze.Uv.X * (d.Width - 1)), d.Y + (int)(gaze.Uv.Y * (d.Height - 1)));
    }

    /// <summary>Переносит экран, на который указывает курсор, туда, куда сейчас смотрит пользователь.</summary>
    public ScreenConfig? BringCursorScreenHere()
    {
        if (Engine?.Stats is not { } stats || !GetCursorPos(out var p)) return null;
        var d = Displays().FirstOrDefault(d => p.X >= d.X && p.X < d.X + d.Width && p.Y >= d.Y && p.Y < d.Y + d.Height);
        var screen = BuildScene(Engine.Target, _displays).Screens.FirstOrDefault(s => s.Display == d?.DeviceName);
        if (screen is null) return null;
        var config = Workspace.Screens.First(s => s.Id == screen.Config.Id);
        config.Yaw = Math.Round(Math.IEEERemainder(stats.YawDeg, 360), 1);
        config.Pitch = Math.Round(Math.Clamp(stats.PitchDeg, -SpaceLayout.MaxPitch(Workspace.Surface), SpaceLayout.MaxPitch(Workspace.Surface)), 1);
        SpaceLayout.Resolve(config, Workspace.Screens, Workspace.Surface);
        UpdateScene();
        RequestArrange();
        return config;
    }

    private bool _test;
    /// <summary>Подставляет очки и вывод для проверки окон. Настройки пользователя после этого не записываются.</summary>
    internal void Attach(GlassesLink glasses, RenderEngine engine) => (_test, Glasses, Engine, Active) = (true, glasses, engine, true);

    public void SaveConfig()
    {
        if (_test) return;
        if (Glasses is GlassesDevice { Calibration: { Measured: true } c }) Config.Glasses.Gyro = SavedGyro.From(c);
        ConfigStore.Save(ConfigPath, Config);
    }

    public Scene BuildScene(DisplayInfo? target, IReadOnlyList<DisplayInfo>? displays = null)
    {
        var ws = Workspace.Clone();
        displays ??= Displays();
        DesktopPlan.ResolveHosts(ws, displays, target?.DeviceName ?? LocalGlasses(displays));
        var screens = new List<ResolvedScreen>();
        foreach (var s in ws.Screens.Where(s => s.Enabled))
        {
            switch (s.Source)
            {
                case ScreenSource.Virtual:
                    if (_monitors && VirtualDisplayDriver.DisplayOf(s, displays) is { } v)
                    {
                        // Windows могла дать не то разрешение, что просили: форма экрана должна совпасть с картинкой.
                        (s.Width, s.Height) = (v.Width, v.Height);
                        screens.Add(new(s, v.DeviceName, 0, v));
                    }
                    break;
                case ScreenSource.Physical:
                    if (DesktopPlan.HostDisplay(displays, s.SourceName, target?.DeviceName ?? LocalGlasses(displays)) is { } d)
                    {
                        s.Width = d.Width;
                        s.Height = d.Height;
                        screens.Add(new(s, d.DeviceName, 0, d));
                    }
                    break;
                case ScreenSource.Window:
                    if (WindowList.Find(s.SourceName) is { } w)
                    {
                        s.Width = w.Width;
                        s.Height = w.Height;
                        screens.Add(new(s, null, w.Handle));
                    }
                    break;
            }
        }
        // Один источник можно показать только один раз: второй захват того же дисплея лишь тратит ресурсы.
        return new Scene(ws, screens.DistinctBy(s => s.Key).ToList(), IsStereo(ws, target));
    }

    private bool IsStereo(Workspace ws, DisplayInfo? target) => target is not null && ws.Stereo switch
    {
        StereoMode.Mono => false,
        StereoMode.SideBySide => true,
        _ => target.Width >= target.Height * 3 && VitureProtocol.VideoModes.FirstOrDefault(m => m.Code == Config.Glasses.VideoMode) is not { Stereo: false, Width: 3840 },
    };

    private async Task ApplyMonitorsCoreAsync()
    {
        if (!Workspace.VirtualScreens.Any() && !_monitors && VirtualDisplayDriver.State != DriverState.Running) { _displays = await Task.Run(Displays); UpdateScene(); return; }
        var target = _wantGlasses ? GlassesDisplay() : null;
        bool arrange = Config.ArrangeDesktop;
        string gpu = Config.VirtualGpu;
        string? card = (Config.Bridge.UseRemote ? null : target?.DeviceName) ?? (await Task.Run(Displays)).FirstOrDefault(d => d.Primary)?.DeviceName;
        Density = Workspace.Density > 0 ? Workspace.Density : await Task.Run(() => RenderEngine.AutoDensity(card));
        _densities = Workspace.Densities(Density);
        var space = Workspace.Dense(_densities);
        var wanted = space.VirtualScreens.ToList();
        _arrangeAt = DateTime.MaxValue;
        // Пока Windows перестраивает дисплеи, захват трогать нельзя: он тормозит и её, и картинку. На экранах остаётся последний кадр.
        Engine?.Hold(true);
        var before = await Task.Run(Displays);
        try
        {
            await Task.Run(() => VirtualDisplayDriver.Apply(wanted, gpu.Length > 0 ? gpu : RenderEngine.AdapterNameFor(card),
                now =>
                {
                    if (arrange) DesktopPlan.Remember(before);
                    return DesktopPlan.Build(space, now, LocalGlasses(now), arrange);
                }));
            _monitors = wanted.Count > 0;
            _displays = await Task.Run(Displays);
            if (GlassesDisplay() is { } d && Engine?.Target is { } shown && Same(shown, d)) Engine.MoveTo(d);
            UpdateScene();
        }
        finally { Engine?.Hold(false); }
    }

    private async Task PrepareGlassesAsync()
    {
        if (Glasses is not { } g) return;
        _saved ??= (await g.GetAsync(VitureProtocol.GetDof), await g.GetAsync(VitureProtocol.GetNativeDisplayMode));
        // Встроенное слежение очков выключаем: изображение стабилизирует сама программа.
        await g.SetAsync(VitureProtocol.SetDof, 0);
        if (!Config.Glasses.SetModeOnStart || _saved.Value.Mode == Config.Glasses.VideoMode) return;
        SetStatus("Переключаю видеорежим очков…");
        await SwitchVideoModeAsync(g, Config.Glasses.VideoMode);
    }

    /// <summary>Включает в очках стереорежим или возвращает прежний плоский. Вывод перезапустится сам, когда Windows увидит новый дисплей.</summary>
    public async Task SetStereoAsync(bool on)
    {
        var c = Config.Glasses;
        bool now = VitureProtocol.IsStereoMode(c.VideoMode) == true;
        if (on && !now) c.FlatMode = c.VideoMode;
        if (Glasses is not { } g) throw new InvalidOperationException("Сначала подключите очки.");
        await _gate.WaitAsync();
        try
        {
            c.VideoMode = on ? (byte)0x37 : c.FlatMode;
            foreach (var w in Config.Workspaces) w.Stereo = StereoMode.Auto;
            SettingsChanged?.Invoke();
            bool running = Engine is not null;
            CloseEngine();
            SetStatus(on ? "Включаю 3D…" : "Возвращаю 2D…");
            await SwitchVideoModeAsync(g, c.VideoMode);
            if (!running) SetStatus(on ? "Очки в режиме 3D" : "Очки в режиме 2D");
        }
        finally { _gate.Release(); }
        if (on && VitureProtocol.IsStereoMode(c.VideoMode) != true) throw new InvalidOperationException("Очки не приняли режим 3D, остаюсь в 2D.");
    }

    /// <summary>Включён ли в очках стереорежим.</summary>
    public bool IsStereoOn => Engine?.Target is not null ? Engine.Stats?.Stereo == true : VitureProtocol.IsStereoMode(Config.Glasses.VideoMode) == true;

    /// <summary>Переключает видеорежим и проверяет, что очки его приняли; если нет, включает ближайший рабочий.</summary>
    public async Task SwitchVideoModeAsync(GlassesLink g, byte wanted)
    {
        if (await TryVideoModeAsync(g, wanted)) return;
        static string Name(byte code) => VitureProtocol.VideoModes.FirstOrDefault(m => m.Code == code)?.Name ?? $"0x{code:X2}";
        foreach (byte mode in VitureProtocol.VideoModeFallbacks(wanted))
        {
            if (!await TryVideoModeAsync(g, mode)) continue;
            Log.Warn($"Очки не приняли режим «{Name(wanted)}», включён «{Name(mode)}».");
            // Запоминаем рабочий: иначе при каждом запуске дисплей снова пропадал бы.
            if (Config.Glasses.VideoMode == wanted) { Config.Glasses.VideoMode = mode; SettingsChanged?.Invoke(); }
            return;
        }
        Log.Warn($"Очки не приняли режим «{Name(wanted)}» и запасные.");
    }

    private static async Task<bool> TryVideoModeAsync(GlassesLink g, byte mode)
    {
        DisplayManager.Modes.Forget();
        await g.SetAsync(VitureProtocol.SetNativeDisplayMode, mode);
        await Task.Delay(3000);
        int now = await g.GetAsync(VitureProtocol.GetNativeDisplayMode);
        // Нет ответа — не повод перебирать режимы.
        return now < 0 || now == mode;
    }

    /// <summary>Ждёт дисплей очков; если его нет, один раз переключает режим туда и обратно — так очки объявляют дисплей заново.</summary>
    private async Task<DisplayInfo?> FindGlassesDisplayAsync()
    {
        if (await WaitForGlassesDisplayAsync() is { } found) return found;
        if (Glasses is not { } g) return null;
        int current = await g.GetAsync(VitureProtocol.GetNativeDisplayMode);
        if (current <= 0) return null;
        SetStatus("Дисплея очков не видно, переключаю видеорежим…");
        await TryVideoModeAsync(g, VitureProtocol.VideoModeFallbacks((byte)current).First());
        await TryVideoModeAsync(g, (byte)current);
        return await WaitForGlassesDisplayAsync();
    }

    private async Task<DisplayInfo?> WaitForGlassesDisplayAsync()
    {
        bool extended = false;
        for (int i = 0; i < 40; i++)
        {
            if (GlassesDisplay() is { } d)
            {
                // На другом компьютере дисплей готовит он сам.
                if (Bridge is not null) return d;
                if (d.CloneCount > 1 && !extended) { extended = true; DisplayManager.ExtendDesktop(); }
                else
                {
                    if (DisplayManager.UseBestMode(d)) await Task.Delay(500);
                    return GlassesDisplay();
                }
            }
            else if (Glasses is null && Config.OutputDisplay.Length == 0 && i > 4) return null;
            await Task.Delay(200);
        }
        return null;
    }

    private void StartEngine(DisplayInfo? target)
    {
        ScreenCapture.Compatible = Config.CompatibleCapture;
        _displays = Displays();
        if (Bridge is not null) Bridge.Detail = Config.Bridge.Detail;
        var engine = new RenderEngine(target, BuildScene(target, _displays), () => TestPose ?? Glasses?.Pose ?? default, target is null ? null : Bridge);
        engine.Stopped += error =>
        {
            if (!ReferenceEquals(Engine, engine)) return;
            Engine = null;
            if (target is null) Active = false;
            SetStatus(error is null ? "Предпросмотр закрыт" : $"Ошибка вывода: {error.Message}");
        };
        engine.GazeMoved = Gaze.OnGaze;
        Engine = engine;
        _missing = 0;
        lock (_wearGate) _worn = new();
        LogPlaces();
        Gaze.Start();
        SetThreadExecutionState(0x80000003);
        RefreshAudio();
        SetStatus(Running(target));
    }

    private string Running(DisplayInfo? target) => target is null ? "Предпросмотр запущен" : $"Вывод в очки{(Bridge is null ? "" : " через мост")}: {target.Width}×{target.Height} · {target.Hz} Гц{(target.Width >= target.Height * 3 ? " · режим 3D" : "")}";

    private AudioRouter? _audio;
    public void SetAudioVolume(double volume)
    {
        Config.Audio.Volume = volume;
        if (_audio is { } router) router.Gain = (float)(volume / 100);
    }

    public void RefreshAudio()
    {
        _audio?.Dispose();
        _audio = null;
        if (Engine?.Target is null || Config.Audio.Mode == AudioMode.Off) return;
        _audio = new AudioRouter(Config.Audio, Bridge, Muted);
    }

    public string AudioStatus => Config.Audio.Mode == AudioMode.Off ? "" : _audio?.Status ?? "Звук пойдёт, когда начнётся вывод в очки.";

    private void Muted(string device) { Config.Audio.MutedDevice = device; SettingsChanged?.Invoke(); }

    private void CloseEngine()
    {
        _audio?.Dispose();
        _audio = null;
        Gaze.Stop();
        var engine = Engine;
        Engine = null;
        engine?.Dispose();
        SetThreadExecutionState(0x80000000);
    }

    private async Task StopCoreAsync(bool keepMonitors)
    {
        CloseEngine();
        bool wasActive = Active;
        Active = false;
        if (!keepMonitors)
        {
            _monitors = false;
            if (wasActive || VirtualDisplayDriver.State == DriverState.Running) await Task.Run(DisableMonitors);
            if (_saved is { } s && Glasses is { } g && Config.Glasses.RestoreOnStop)
            {
                if (Config.Glasses.SetModeOnStart && s.Mode > 0 && s.Mode != Config.Glasses.VideoMode) await g.SetAsync(VitureProtocol.SetNativeDisplayMode, (byte)s.Mode);
                if (s.Dof >= 0) await g.SetAsync(VitureProtocol.SetDof, (byte)s.Dof);
            }
            _saved = null;
        }
    }

    private static void DisableMonitors()
    {
        if (!VirtualDisplayDriver.IsAdministrator) return;
        // Откат не должен заслонять ошибку, из-за которой он начался, и мешать остановке.
        try
        {
            VirtualDisplayDriver.SetEnabled(false);
            // Дисплеи исчезают из списка не сразу.
            for (int i = 0; i < 20 && VirtualDisplayDriver.VirtualDisplays().Count > 0; i++) Thread.Sleep(100);
            DesktopPlan.Restore();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Log.Error("Отключение виртуальных мониторов", e); }
    }

    private void SetStatus(string text)
    {
        Status = text;
        Log.Info(text);
        Changed?.Invoke();
    }

    /// <summary>Аварийное и обычное завершение: виртуальные мониторы не должны остаться без программы.</summary>
    public void Dispose()
    {
        CloseEngine();
        try
        {
            if (!Config.KeepVirtualMonitors && Active) DisableMonitors();
            Active = false;
            Network?.Dispose();
            Host?.Dispose();
            Firewall.Remove();
            Glasses?.Dispose();
            Bridge?.Dispose();
        }
        catch (Exception e) { Log.Error("Завершение", e); }
    }

    private struct POINT { public int X, Y; }
    private struct POWER { public byte AcLine, BatteryFlag, BatteryPercent, Saver; public uint Life, FullLife; }
    [DllImport("kernel32")] private static extern bool GetSystemPowerStatus(out POWER power);
    [DllImport("user32")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32")] private static extern uint SetThreadExecutionState(uint flags);
}

public sealed record WindowInfo(nint Handle, string Title, int Width, int Height);

/// <summary>Окна приложений, которые можно вынести отдельным экраном.</summary>
public static class WindowList
{
    public static List<WindowInfo> GetAll()
    {
        var result = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetWindowLongW(hwnd, -20) is var ex && (ex & 0x80) != 0) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == Environment.ProcessId) return true;
            var text = new StringBuilder(256);
            if (GetWindowTextW(hwnd, text, text.Capacity) == 0) return true;
            if (DwmGetWindowAttribute(hwnd, 9, out RECT r, 16) != 0) return true;
            if (r.Right - r.Left >= 100 && r.Bottom - r.Top >= 100) result.Add(new(hwnd, text.ToString(), r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, 0);
        return result;
    }

    public static WindowInfo? Find(string title)
    {
        if (title.Length == 0) return null;
        var all = GetAll();
        return all.FirstOrDefault(w => w.Title == title) ?? all.FirstOrDefault(w => w.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
    }

    private struct RECT { public int Left, Top, Right, Bottom; }
    private delegate bool WindowProc(nint hwnd, nint data);
    [DllImport("user32")] private static extern bool EnumWindows(WindowProc proc, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int max);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
}
