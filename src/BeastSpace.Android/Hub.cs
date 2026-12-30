using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Hardware.Usb;
using Android.Media.Projection;
using Android.Net.Wifi;
using Android.OS;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;

using OperationCanceledException = System.OperationCanceledException;

namespace BeastSpace.Droid;

public sealed class PhoneScreenConfig
{
    public double Distance { get; set; } = 2;
    public double DiagonalInches { get; set; } = 60;
    public double Curvature { get; set; }
    public ScreenContent Content { get; set; }
    public FollowMode Follow { get; set; }
    public SpaceBackground Background { get; set; }
    public double Fov { get; set; } = 58;
    public double IpdMm { get; set; } = 65;
    public double PredictionMs { get; set; } = 20;

    /// <summary>Стоящий вертикально телефон с той же диагональю не поместился бы в очки по высоте: он ниже, чтобы был виден целиком.</summary>
    public ScreenConfig ToScreen(int width, int height) => new() { Width = width, Height = height, Distance = Distance, DiagonalInches = DiagonalInches * (height > width ? 0.68 * Math.Sqrt(1 + (double)width * width / height / height) : 1), Curvature = Curvature, Content = Content };

    public void Normalize()
    {
        static double Fix(double v, double min, double max, double usual) => double.IsFinite(v) ? Math.Clamp(v, min, max) : usual;
        Distance = Fix(Distance, 0.5, 10, 2);
        DiagonalInches = Fix(DiagonalInches, 10, 250, 60);
        Curvature = Fix(Curvature, 0, 100, 0);
        Fov = Fix(Fov, 30, 100, 58);
        IpdMm = Fix(IpdMm, 50, 80, 65);
        PredictionMs = Fix(PredictionMs, 0, 60, 20);
        if (!Enum.IsDefined(Content)) Content = ScreenContent.Flat;
        if (!Enum.IsDefined(Follow)) Follow = FollowMode.Anchored;
        if (!Enum.IsDefined(Background) || Background == SpaceBackground.Photo) Background = SpaceBackground.None;
    }
}

/// <summary>Компьютер, к которому уже подключались: адреса запоминаются, чтобы позже попасть на него через VPN.</summary>
public sealed class SavedComputer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Addresses { get; set; } = [];
}

public sealed class PhoneConfig
{
    /// <summary>Экраны в пространстве держит чип очков: без задержки и дрожи, но это один экран — тот, где мышь.</summary>
    public bool GlassesAnchor { get; set; } = true;
    public BridgeConfig Bridge { get; set; } = new();
    public GlassesConfig Glasses { get; set; } = new();
    public PhoneScreenConfig Screen { get; set; } = new();
    public List<SavedComputer> Computers { get; set; } = [];
    /// <summary>Поток видео с компьютера, Мбит/с; 0 — по сети: дома больше, через VPN меньше.</summary>
    public int Bitrate { get; set; }
    /// <summary>Скорость тачпада.</summary>
    public double PointerSpeed { get; set; } = 1.6;
    public string Voice { get; set; } = "ru-RU";

    public static PhoneConfig Load(string path)
    {
        PhoneConfig c;
        try { c = File.Exists(path) ? JsonSerializer.Deserialize<PhoneConfig>(File.ReadAllText(path), ConfigStore.Json) ?? new() : new(); }
        catch (JsonException) { c = new(); }
        c.Bridge ??= new();
        c.Glasses ??= new();
        c.Screen ??= new();
        c.Glasses.GyroBias = c.Glasses.GyroBias is { Length: 3 } b ? b : [0, 0, 0];
        c.Bridge.Normalize();
        // Телефон очки только отдаёт.
        c.Bridge.UseRemote = false;
        c.Screen.Normalize();
        c.Computers = (c.Computers ?? []).Where(x => x is { Id: not null, Addresses.Count: > 0 }).Take(8).ToList();
        c.PointerSpeed = double.IsFinite(c.PointerSpeed) ? Math.Clamp(c.PointerSpeed, 0.5, 5) : 1.6;
        return c;
    }

    public void Save(string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, ConfigStore.Json));
        File.Move(temp, path, true);
    }
}

/// <summary>Вопрос «отдать очки этому компьютеру?», на который отвечает человек.</summary>
public sealed class PairQuestion(PairRequest request)
{
    public PairRequest Request => request;
    public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Всё, что живёт дольше экрана приложения: очки, мост, список компьютеров, экран телефона в очках.</summary>
public sealed class Hub : IBridgeOwner
{
    private const string Permission = "io.github.whodafami.beastspace.USB";
    public static Hub? Current { get; private set; }

    private readonly Context _app;
    private readonly string _path;
    private readonly UsbManager _usb;
    private readonly Handler _ui = new(Looper.MainLooper!);
    private readonly Receiver _receiver;
    private readonly CancellationTokenSource _cancel = new();
    private readonly WifiManager.MulticastLock? _multicast;
    private readonly WifiManager.WifiLock? _wifi;
    private readonly PowerManager.WakeLock? _awake;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _callPause = new();
    private readonly bool _demo;
    private int _offering;
    private bool _asked;
    private string _usbSeen = "", _displaysSeen = "", _logSentTo = "";
    /// <summary>Почему очков нет; пусто — очки открыты.</summary>
    public string GlassesProblem { get; private set; } = "";
    private volatile GlassesLink? _glasses;
    /// <summary>Samsung DeX занял очки.</summary>
    public bool DexOn { get; private set; }
    private readonly DofKeeper _dof = new();

    public PhoneConfig Config { get; }
    public GlassesLink? Glasses => _glasses;
    public BridgeHost Host { get; }
    public Discovery Network { get; }
    public PhoneScene? Scene { get; private set; }
    public string SceneError { get; private set; } = "";
    /// <summary>Открытое приложение; null, когда его свернули насовсем.</summary>
    public Activity? Activity { get; set; }
    public PairQuestion? Question { get; private set; }
    /// <summary>Из любого потока.</summary>
    public event Action? Changed;
    /// <summary>Очками сейчас пользуются: экран телефона гасить нельзя, вместе с ним погаснут и очки.</summary>
    public bool Busy => Host.Client is not null || Scene is not null;

    public static Hub Start(Context context, string? demo = null) => Current ??= new Hub(context.ApplicationContext!, demo);

    private Hub(Context app, string? demo)
    {
        _app = app;
        _path = Path.Combine(app.FilesDir!.AbsolutePath, "config.json");
        Config = PhoneConfig.Load(_path);
        BridgeHost.DefaultName = Build.Model is { Length: > 0 } model ? model : "Телефон";
        Log.Info($"BeastSpace для Android {Version(app)}, Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}), {Build.Manufacturer} {Build.Model}, показ поверх приложений: {(GlassesOutput.CanOverlay(app) ? "разрешён" : "нет")}.");
        _usb = (UsbManager)app.GetSystemService(Context.UsbService)!;
        if (app.GetSystemService(Context.WifiService) is WifiManager wifi)
        {
            // Без этого Android выбрасывает визитки компьютеров, а Wi-Fi засыпает между кадрами.
            _multicast = wifi.CreateMulticastLock("BeastSpace")!;
            _multicast.SetReferenceCounted(false);
            _multicast.Acquire();
#pragma warning disable CA1422 // до Android 10 другого режима нет
            _wifi = wifi.CreateWifiLock(OperatingSystem.IsAndroidVersionAtLeast(29) ? Android.Net.WifiMode.FullLowLatency : Android.Net.WifiMode.FullHighPerf, "BeastSpace")!;
#pragma warning restore CA1422
            _wifi.SetReferenceCounted(false);
        }
        _awake = ((PowerManager)app.GetSystemService(Context.PowerService)!).NewWakeLock(WakeLockFlags.Partial, "BeastSpace:glasses");
        _awake?.SetReferenceCounted(false);
        _demo = demo is not null;
        if (_demo) _glasses = new DemoGlasses(demo == "still");
        var platform = new AndroidHost(app, () => Activity, KeepAwake);
        Host = new BridgeHost(Config.Bridge, this, () => _glasses, platform);
        // Мост только что придумал имя и код: без записи они менялись бы при каждом запуске.
        Save();
        Network = new Discovery(Beacon, AndroidHost.Networks);
        Host.Changed += () => { if (Host.Client is null) { Remote = null; _greeted = ""; } Network.Announce(); Notify(); };
        Host.RemoteReceived += OnRemote;
        Host.Changed += SendLog;
        Log.Written += line => Host.Send(BridgeMessage.PhoneLog, System.Text.Encoding.UTF8.GetBytes(line));
        Network.Changed += Notify;
        Network.Called += OnCalled;
        _receiver = new Receiver(this);
        var filter = new IntentFilter(UsbManager.ActionUsbDeviceDetached);
        filter.AddAction(UsbManager.ActionUsbDeviceAttached);
        filter.AddAction(Permission);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) app.RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported); else app.RegisterReceiver(_receiver, filter);
        _ = Task.Run(WatchAsync);
    }

    public static string Version(Context c) => c.PackageManager!.GetPackageInfo(c.PackageName!, (Android.Content.PM.PackageInfoFlags)0)!.VersionName ?? "";

    private void Notify() => Changed?.Invoke();
    public void Save() { try { Config.Save(_path); } catch (IOException e) { Log.Warn($"Настройки не сохранились: {e.Message}"); } }

    private BridgeBeacon Beacon() => new(BridgeBeacon.AppName, BridgeConfig.Protocol, Config.Bridge.Id, BridgeHost.DisplayName(Config.Bridge), Version(_app), Host?.Port ?? 0, _glasses is not null, Host?.Client is not null || Scene is not null, false, false);

    private void KeepAwake(bool on)
    {
        if (on) { _awake?.Acquire(); _wifi?.Acquire(); }
        else { if (_awake is { IsHeld: true }) _awake.Release(); if (_wifi is { IsHeld: true }) _wifi.Release(); }
    }

    // ───────────── Очки ─────────────

    private async Task WatchAsync()
    {
        int seconds = 0;
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                LogDisplays();
                if (_glasses is null) await OpenGlassesAsync();
                if (_glasses is not null) GlassesProblem = "";
                if (_glasses is HidGlasses own) await own.ReviveImuAsync();
                // Свободные очки не трогаем: встроенное закрепление и кнопки остаются человеку.
                if (_glasses is { } free) await _dof.TickAsync(free, Busy && !Config.GlassesAnchor, seconds % 5 == 0);
                // Пока очками пользуется компьютер, за встроенным 3DoF следит он.
                if (Scene is not null && !Config.GlassesAnchor && _glasses is { } mine && seconds % 5 == 0) await mine.HoldDofOffAsync();
                // Раз в пять минут: по этим строкам видно, отчего уходят экраны.
                if (seconds++ % 300 == 60 && _glasses is HidGlasses g)
                {
                    SaveGyro();
                    Log.Info($"Гироскоп: {g.Temperature:F1} °C, {g.ImuRate:F0} Гц, эталон {(g.BiasReady ? "есть" : "не снят")}, возможная ошибка {g.Calibration.Error * 180 / MathF.PI * 60:F1}°/мин.");
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log.Error("Очки", e); }
            try { await Task.Delay(1000, _cancel.Token); } catch (System.OperationCanceledException) { return; }
        }
    }

    private async Task OpenGlassesAsync()
    {
        LogUsb();
        if (UsbGlasses.Find(_usb) is not { } device)
        {
            _asked = false;
            GlassesProblem = _usbSeen.Length == 0 ? "Телефон не видит по USB ни одного устройства." : $"Среди USB-устройств телефона нет Beast: {_usbSeen}.";
            return;
        }
        if (!_usb.HasPermission(device))
        {
            GlassesProblem = "Очки видны, но нет разрешения на USB. Нажмите «Разрешить доступ к очкам».";
            if (_asked) return;
            _asked = true;
            Log.Info("Прошу разрешение на USB очков.");
            var intent = PendingIntent.GetBroadcast(_app, 0, new Intent(Permission).SetPackage(_app.PackageName), OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0);
            _ui.Post(() => _usb.RequestPermission(device, intent));
            return;
        }
        if (UsbGlasses.TryOpen(_usb, device, Config.Glasses.Calibration, Config.Glasses.Adjustment) is not { } g)
        {
            GlassesProblem = "Разрешение есть, но очки не открылись. Переподключите их; подробности в журнале.";
            await Task.Delay(3000);
            return;
        }
        g.Disconnected += () => Drop(g);
        g.Reported += (id, value) => OnReport(g, id, value);
        g.Adjusted += () => { Config.Glasses.Adjustment = g.Adjustment!.Value; Save(); Notify(); };
        _glasses = g;
        await g.StartImuAsync(Config.Glasses.ImuRateCode);
        // После переподключения очки могли вернуться к встроенному слежению, а картинка уже наша.
        if (Busy && !Config.GlassesAnchor) await g.SetAsync(VitureProtocol.SetDof, 0);
        Network.Announce();
        Notify();
    }

    /// <summary>Спросить разрешение на USB ещё раз: первое окно легко пропустить.</summary>
    public void AskAgain() => _asked = false;

    private void LogUsb()
    {
        string seen = string.Join(", ", _usb.DeviceList?.Values.Select(d => $"{d.VendorId:X4}:{d.ProductId:X4} {d.ProductName}") ?? []);
        if (seen == _usbSeen) return;
        _usbSeen = seen;
        Log.Info($"USB телефона: {(seen.Length > 0 ? seen : "пусто")}.");
    }

    private void LogDisplays()
    {
        var all = ((Android.Hardware.Display.DisplayManager)_app.GetSystemService(Context.DisplayService)!).GetDisplays() ?? [];
        string seen = string.Join("; ", all.Select(d => $"{d.DisplayId} «{d.Name}» {d.GetMode()?.PhysicalWidth}×{d.GetMode()?.PhysicalHeight}@{d.GetMode()?.RefreshRate:F0}, {d.Flags}"));
        bool dex = AndroidHost.DexOn(_app);
        if (dex != DexOn) { DexOn = dex; Notify(); }
        seen += dex ? ". Samsung DeX включён" : "";
        if (seen == _displaysSeen) return;
        _displaysSeen = seen;
        Log.Info($"Дисплеи телефона: {seen}. Поверх приложений: {(GlassesOutput.CanOverlay(_app) ? "разрешено" : "нет")}.");
    }

    /// <summary>Только что подключившийся компьютер получает прошлые строки журнала, дальше они идут по одной.</summary>
    private void SendLog()
    {
        string client = Host.Client ?? "";
        if (client == _logSentTo) return;
        _logSentTo = client;
        if (client.Length == 0) return;
        try
        {
            var tail = File.ReadAllLines(Log.FilePath).TakeLast(300);
            string text = LogReport.Clean(string.Join('\n', tail), Build.User ?? "", Build.Host ?? "");
            Host.Send(BridgeMessage.PhoneLog, System.Text.Encoding.UTF8.GetBytes(text));
        }
        catch (IOException e) { Log.Warn(e.Message); }
    }

    /// <summary>Кнопка R1 на очках: коротко — встроенный 3DoF, он мешал бы нашему; долго — центр.</summary>
    private void OnReport(GlassesLink g, ushort id, int value)
    {
        if (id == VitureProtocol.ReportDof && value != 0 && Busy && !Config.GlassesAnchor) _ = g.SetAsync(VitureProtocol.SetDof, 0);
        else if (id == VitureProtocol.ReportRecenter) Scene?.Recenter();
        else if (id == VitureProtocol.ReportWear && _worn.Update(value == 1, System.Environment.TickCount64 / 1000.0)) Scene?.Recenter();
    }
    private readonly WearWatch _worn = new();

    private void Drop(GlassesLink g)
    {
        if (!ReferenceEquals(_glasses, g)) return;
        SaveGyro();
        _glasses = null;
        Task.Run(g.Dispose);
        Network.Announce();
        Notify();
    }

    public void SaveGyro()
    {
        if (_glasses is not HidGlasses { Calibration: { Measured: true } c }) return;
        Config.Glasses.Gyro = SavedGyro.From(c);
        Save();
    }

    private sealed class Receiver(Hub hub) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == UsbManager.ActionUsbDeviceDetached && hub._glasses is UsbGlasses g && UsbGlasses.Find(hub._usb) is null) hub.Drop(g);
            if (intent?.Action == Permission) Log.Info($"Разрешение на USB: {(intent.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false) ? "дано" : "отказано")}.");
            hub.Notify();
        }
    }

    // ───────────── Экран телефона в очках ─────────────

    public void ShowPhone(MediaProjection projection)
    {
        HidePhone();
        SceneError = "";
        if (AndroidHost.GlassesDisplay(_app) is not { } display) { SceneError = "Дисплея очков не видно."; projection.Stop(); Notify(); return; }
        if (Host.Client is not null) Host.Release();
        var scene = new PhoneScene(_app, Activity, display, projection, () => _glasses, () => Config.Screen);
        scene.Ended += reason => _ui.Post(() => { if (!ReferenceEquals(Scene, scene)) return; SceneError = reason; HidePhone(); });
        Scene = scene;
        KeepAwake(true);
        Notify();
    }

    public void HidePhone()
    {
        var scene = Scene;
        if (scene is null) return;
        Scene = null;
        scene.Dispose();
        KeepAwake(Host.Client is not null);
        Notify();
    }

    // ───────────── Пульт ─────────────

    private string _greeted = "";
    private volatile bool _wantStart;

    /// <summary>Что сейчас на подключённом компьютере; null — не подключён или там старая версия.</summary>
    public RemoteState? Remote { get; private set; }
    /// <summary>Поток для нынешней сети, если человек не выбрал свой.</summary>
    public int AutoBitrate { get; private set; } = 80;

    public void Input(InputKind kind, int a = 0, int b = 0, string text = "") => Host.Send(BridgeMessage.Input, new BeastSpace.Core.RemoteInput(kind, a, b, text).Pack());
    public void Command(string op, string id = "", string value = "", double number = 0) => Host.Send(BridgeMessage.Command, JsonSerializer.SerializeToUtf8Bytes(new RemoteCommand(op, id, value, number)));

    private void OnRemote(byte[] data)
    {
        RemoteState? state;
        try { state = JsonSerializer.Deserialize<RemoteState>(data); }
        catch (JsonException e) { Log.Warn($"Пульт: {e.Message}"); return; }
        if (state is not { Screens: not null, Addresses: not null, Id: not null } || Host.Client is not { } client) return;
        _ui.Post(() =>
        {
            if (Host.Client != client) return;
            Remote = state;
            if (_greeted != client)
            {
                _greeted = client;
                string used = client[..client.LastIndexOf(':')];
                Remember(state, used);
                // Через VPN канал узкий: большой поток копил бы задержку.
                bool home = System.Net.IPAddress.TryParse(used, out var ip) && AndroidHost.Networks().Any(n => SameNetwork(n, ip));
                AutoBitrate = home ? 40 : 20;
                Command("bitrate", number: Config.Bitrate > 0 ? Config.Bitrate : AutoBitrate);
                if (_wantStart && !state.Showing) Command("start");
                _wantStart = false;
            }
            Notify();
        });
    }

    private static bool SameNetwork(LocalNetwork n, System.Net.IPAddress ip)
    {
        byte[] a = n.Address.GetAddressBytes(), b = ip.GetAddressBytes(), m = n.Mask.GetAddressBytes();
        return b.Length == 4 && Enumerable.Range(0, 4).All(i => (a[i] & m[i]) == (b[i] & m[i]));
    }

    private void Remember(RemoteState state, string used)
    {
        var old = Config.Computers.FirstOrDefault(c => c.Id == state.Id);
        var addresses = state.Addresses.Prepend(used).Concat(old?.Addresses ?? []).Distinct().Take(8).ToList();
        Config.Computers.RemoveAll(c => c.Id == state.Id || c.Id.Length == 0 && c.Addresses.Contains(used));
        Config.Computers.Insert(0, new SavedComputer { Id = state.Id, Name = state.Name, Addresses = addresses });
        Save();
    }

    /// <summary>Подключается к компьютеру по запомненным или введённым адресам: так он доступен и через VPN.</summary>
    public Task ConnectAsync(SavedComputer computer, Action<string> digits, CancellationToken cancel) =>
        GiveAsync(new BridgeDevice(computer.Id, computer.Name, Version(_app), BridgeConfig.Protocol, BridgeConfig.DefaultPort, false, false, false, computer.Addresses), digits, cancel);

    // ───────────── Мост ─────────────

    async Task<bool> IBridgeOwner.ConfirmAsync(PairRequest request, CancellationToken cancel)
    {
        var question = new PairQuestion(request);
        Question = question;
        Notify();
        if (Activity is null) GlassesService.Ask(_app, request.Name);
        using (cancel.Register(() => question.Answer.TrySetResult(false)))
        {
            bool yes = await question.Answer.Task;
            Question = null;
            Notify();
            return yes;
        }
    }

    Task<bool> IBridgeOwner.GiveGlassesAsync(bool insist)
    {
        if (Scene is null) return Task.FromResult(true);
        if (!insist) return Task.FromResult(false);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(() => { HidePhone(); done.TrySetResult(true); });
        return done.Task;
    }

    void IBridgeOwner.SettingsChanged() => Save();
    // Телефон чужих очков не берёт: рисовать для них ему нечего.
    BridgeWish? IBridgeOwner.WishFor(string id) => null;
    bool IBridgeOwner.CanReceive => false;
    void IBridgeOwner.Received(BridgePeer peer, BridgeConnection link) => link.Dispose();
    void IBridgeOwner.Refused(string id, BridgeAnswer answer) { }

    /// <summary>Отдаёт очки компьютеру из списка.</summary>
    public async Task GiveAsync(BridgeDevice device, Action<string> digits, CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref _offering, 1) == 1) throw new InvalidOperationException("Подключение уже идёт.");
        _wantStart = true;
        try { await Task.Run(() => Host.OfferAsync(device, true, digits, cancel), CancellationToken.None); }
        finally { Volatile.Write(ref _offering, 0); }
    }

    /// <summary>Компьютер просит очки, а сам подключиться не может: подключаемся к нему.</summary>
    private void OnCalled(BridgeDevice device)
    {
        if (Host.ClientId == device.Id || _callPause.TryGetValue(device.Id, out var until) && DateTime.UtcNow < until || Interlocked.Exchange(ref _offering, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await Host.OfferAsync(device, false, null, CancellationToken.None); }
            catch (Exception e)
            {
                Log.Warn($"Мост: просьба от {device.Addresses.FirstOrDefault()}: {e.Message}");
                _callPause[device.Id] = DateTime.UtcNow.AddSeconds(8);
            }
            finally { Volatile.Write(ref _offering, 0); }
        });
    }

    /// <summary>Полная остановка: очки свободны для других программ.</summary>
    public void Stop()
    {
        Current = null;
        _cancel.Cancel();
        SaveGyro();
        HidePhone();
        _app.UnregisterReceiver(_receiver);
        var glasses = _glasses;
        _glasses = null;
        KeepAwake(false);
        if (_multicast is { IsHeld: true }) _multicast.Release();
        Task.Run(() => { Network.Dispose(); Host.Dispose(); glasses?.Dispose(); Log.Info("Остановлено."); });
    }
}
