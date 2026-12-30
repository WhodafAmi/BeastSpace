using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Bridge;

/// <summary>Кто просит очки в первый раз и какие цифры должны быть у него на экране.</summary>
/// <param name="Offer">Тот компьютер отдаёт свои очки, а не просит здешние.</param>
public sealed record PairRequest(string Name, string Address, string Digits, bool Offer = false);

/// <summary>Решения, которые хозяин очков принимает не сам.</summary>
public interface IBridgeOwner
{
    /// <summary>Спросить человека. При отмене токена вопрос пора убрать, ответ — нет.</summary>
    Task<bool> ConfirmAsync(PairRequest request, CancellationToken cancel);
    /// <summary>Освободить очки. false — ими пользуются здесь, а просьба не настойчивая.</summary>
    Task<bool> GiveGlassesAsync(bool insist);
    /// <summary>Изменился список знакомых: пора сохранить настройки.</summary>
    void SettingsChanged();
    /// <summary>Ждут ли здесь очки этого компьютера.</summary>
    BridgeWish? WishFor(string id);
    /// <summary>Можно ли принять очки, которые отдают без просьбы.</summary>
    bool CanReceive { get; }
    /// <summary>Компьютер с очками подключился сам.</summary>
    void Received(BridgePeer peer, BridgeConnection link);
    /// <summary>Компьютер с очками ответил на просьбу отказом.</summary>
    void Refused(string id, BridgeAnswer answer);
}

/// <summary>Просьба к компьютеру с очками подключиться сюда.</summary>
/// <param name="Take">Человек выбрал его сам: забрать очки, даже если они там заняты.</param>
/// <param name="Digits">Показать цифры для сверки; null — связь восстанавливается сама, знакомиться не с кем.</param>
public sealed record BridgeWish(string Id, bool Take, Action<string>? Digits, CancellationToken Cancel);

/// <summary>
/// Компьютер, к которому подключены очки: отдаёт датчики и команды, принимает и показывает картинку. Клиент один.
/// Ждёт подключений всё время работы программы и без клиента ничего не расходует.
/// </summary>
public sealed class BridgeHost : IDisposable
{
    public const ushort Recalibrate = 0xFFFF, Adjust = 0xFFFE, HoldButtons = 0xFFFD;
    private readonly Func<GlassesLink?> _glasses;
    private readonly IHostPlatform _platform;
    private readonly BridgeConfig _config;
    private readonly IBridgeOwner _owner;
    private readonly TcpListener _listener;
    private readonly AutoResetEvent _wake = new(false);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _declined = new();
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _cancel = new();
    private readonly PoseTracker _tracker;
    private readonly Thread _pump;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _pending = new(4);
    private BridgeConnection? _client;
    private IBridgeViewer? _viewer;
    private GlassesLink? _subscribed;
    private volatile HostDisplay? _display;
    private volatile string _error = "";
    private int _generation, _asking;
    private string _clientId = "";
    private volatile bool _kept;

    public event Action? Changed;
    /// <summary>Состояние компьютера для пульта (JSON); приходит из сетевого потока.</summary>
    public event Action<byte[]>? RemoteReceived;
    private readonly System.Threading.Channels.Channel<(BridgeMessage Type, byte[] Data)> _outbox =
        System.Threading.Channels.Channel.CreateBounded<(BridgeMessage, byte[])>(new System.Threading.Channels.BoundedChannelOptions(256) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });

    /// <summary>Ввод и настройки с пульта. Из любого потока, не ждёт сеть и сохраняет порядок.</summary>
    public void Send(BridgeMessage type, byte[] data) { if (_client is not null) _outbox.Writer.TryWrite((type, data)); }

    private async Task SendLoop()
    {
        await foreach (var (type, data) in _outbox.Reader.ReadAllAsync())
            if (_client is { } c) TrySend(c, () => c.Send(type, data.AsSpan()));
    }
    public IBridgeViewer? Viewer => _viewer;
    /// <summary>Адрес подключённого компьютера.</summary>
    public string? Client => _client?.Remote;
    public string ClientName { get; private set; } = "";
    public string ClientId => _client is null ? "" : _clientId;
    public string Status { get; private set; } = Waiting;
    private const string Waiting = "Жду подключения";
    public int Port { get; }

    public BridgeHost(BridgeConfig config, IBridgeOwner owner, Func<GlassesLink?> glasses, IHostPlatform platform)
    {
        (_config, _owner, _glasses, _platform) = (config, owner, glasses, platform);
        if (!BridgeCode.IsSecret(config.ShareSecret)) config.ShareSecret = BridgeCode.NewSecret();
        _tracker = new PoseTracker(glasses);
        _platform.AllowIncoming();
        _listener = Listen(config.Port);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _certificate = CreateCertificate();
        _ = AcceptLoop();
        _ = Task.Run(SendLoop);
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "Мост: датчики", Priority = ThreadPriority.Highest };
        _pump.Start();
        Log.Info($"Мост ждёт подключений на порту {Port}, адрес {_platform.LocalAddress()}.");
        CheckFirewall();
    }

    /// <summary>Порт могла занять другая программа или Windows: другие компьютеры узнают новый из визитки.</summary>
    private static TcpListener Listen(int port)
    {
        foreach (int p in new[] { port, port + 1, port + 2, 0 })
        {
            if (p > 65535) continue;
            var listener = new TcpListener(IPAddress.Any, p);
            try { listener.Start(4); return listener; }
            catch (SocketException e) { listener.Dispose(); Log.Warn($"Мост: порт {p} недоступен ({e.SocketErrorCode})."); }
        }
        throw new InvalidOperationException("Нет свободного порта: другие компьютеры не смогут подключиться к этому.");
    }

    /// <summary>Что в брандмауэре помешает подключиться; пусто, если помех не видно.</summary>
    public string Obstacle { get; private set; } = "";
    /// <summary>Мешает обычное правило для этой программы: его можно выключить.</summary>
    public bool IsBlocked { get; private set; }

    public void CheckFirewall()
    {
        (IsBlocked, Obstacle) = _platform.CheckIncoming();
        if (Obstacle.Length > 0) Log.Warn($"Мост: {Obstacle}");
    }

    /// <summary>Для подключения вручную, когда компьютеры не видят друг друга в списке.</summary>
    public string Code => new BridgeCode(_platform.LocalAddress(), Port, _config.ShareSecret).ToString();

    /// <summary>Забирает очки обратно. Сам тот компьютер их больше не вернёт, пока там не нажмут «Подключиться».</summary>
    public void Release()
    {
        _kept = true;
        _client?.Dispose();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=BeastSpace", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Schannel не берёт ключ, существующий только в памяти: нужен круг через PKCS#12.
        return X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pkcs12), null);
    }

    private async Task AcceptLoop()
    {
        while (!_cancel.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cancel.Token); }
            catch (Exception e) when (BridgeConnection.IsLinkError(e)) { if (_cancel.IsCancellationRequested) return; continue; }
            // Незнакомцы не должны занимать память: одновременно проверяем не больше четырёх.
            if (!_pending.Wait(0)) { tcp.Dispose(); continue; }
            _ = Task.Run(() => HandshakeAsync(tcp));
        }
    }

    private async Task HandshakeAsync(TcpClient tcp)
    {
        string from = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        bool waiting = true;
        void Free() { if (waiting) { waiting = false; _pending.Release(); } }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(5000);
            using var door = await BridgeDoor.AcceptAsync(tcp, _certificate, timeout.Token);
            var (block, hello) = await door.ReceiveAsync<BridgeHello>(timeout.Token);
            if (hello.Request == BridgeRequest.Pair) await PairAsync(door, block, hello, from, Free, timeout);
            else if (hello.Request == BridgeRequest.PairOffer) await PairOfferedAsync(door, block, hello, from, Free, timeout);
            else if (hello.Request == BridgeRequest.Offer) await OfferedAsync(door, block, hello, from, timeout);
            else await ConnectAsync(door, block, hello, from, timeout);
        }
        catch (Exception e) when (BridgeConnection.IsLinkError(e)) { if (!_cancel.IsCancellationRequested) Log.Warn($"Мост: {from} не подключился: {e.Message}"); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log.Error($"Мост: {from}", e); }
        finally { Free(); }
    }

    private BridgeWelcome Welcome(BridgeAnswer answer, string secret = "") => new(answer, _config.Id, DisplayName(_config), secret);
    /// <summary>Имя по умолчанию: у Android имя компьютера всегда «localhost».</summary>
    public static string DefaultName { get; set; } = Environment.MachineName;
    public static string DisplayName(BridgeConfig config) => config.Name.Length > 0 ? config.Name : DefaultName;

    private async Task ConnectAsync(BridgeDoor door, byte[] proof, BridgeHello hello, string from, CancellationTokenSource timeout)
    {
        Task Refuse(BridgeAnswer answer) => door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(answer), timeout.Token);
        // Свой секрет у каждого знакомого компьютера, общий — для подключения по коду.
        string? secret = _config.Trusted.Where(p => p.Id == hello.Id).Select(p => p.Secret).Append(_config.ShareSecret)
            .FirstOrDefault(s => CryptographicOperations.FixedTimeEquals(proof, BridgeCode.Proof(s, "client", door.CertificateHash)));
        if (secret is null) { Log.Warn($"Мост: {from} незнаком, отказано."); await Refuse(BridgeAnswer.Unknown); return; }
        bool insist = hello.Request == BridgeRequest.Take;
        timeout.CancelAfter(20_000);
        if (!await MayGiveAsync(insist, hello.Id)) { await Refuse(BridgeAnswer.Busy); return; }
        await door.SendAsync(BridgeCode.Proof(secret, "host", door.CertificateHash), Welcome(BridgeAnswer.Ok), timeout.Token);
        Adopt(door.ToConnection(), hello.Id, hello.Name);
    }

    private async Task<bool> MayGiveAsync(bool insist, string id) => (insist || !_kept && (_client is null || _clientId == id)) && await _owner.GiveGlassesAsync(insist);

    /// <summary>С этого момента очками пользуется тот компьютер. Кто из двоих подключился первым, уже не важно.</summary>
    private void Adopt(BridgeConnection connection, string id, string name)
    {
        BridgeConnection? old;
        lock (_gate)
        {
            if (_cancel.IsCancellationRequested) { connection.Dispose(); return; }
            old = _client;
            (_client, _clientId, ClientName, _kept) = (connection, id, BridgeBeacon.CleanName(name), false);
        }
        old?.Dispose();
        CloseViewer();
        _wake.Set();
        SetStatus($"Подключён компьютер {connection.Remote}");
        new Thread(() => ReceiveLoop(connection)) { IsBackground = true, Name = "Мост: приём", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private async Task PairAsync(BridgeDoor door, byte[] commit, BridgeHello hello, string from, Action free, CancellationTokenSource timeout)
    {
        Task Refuse(BridgeAnswer answer) => door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(answer), timeout.Token);
        if (!BridgeBeacon.IsId(hello.Id)) { await Refuse(BridgeAnswer.Declined); return; }
        // Отказ действует полминуты: иначе окно можно было бы показывать без конца.
        if (_declined.TryGetValue(from, out var until) && DateTime.UtcNow < until) { await Refuse(BridgeAnswer.Declined); return; }
        if (Interlocked.Exchange(ref _asking, 1) == 1) { await Refuse(BridgeAnswer.Busy); return; }
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(BridgeDoor.BlockSize);
            await door.SendAsync(nonce, Welcome(BridgeAnswer.Asking), timeout.Token);
            var (clientNonce, _) = await door.ReceiveAsync<BridgeHello>(timeout.Token);
            if (!Pairing.Matches(commit, clientNonce)) throw new IOException("Знакомство нарушено: число не совпало с обещанным.");
            // Человек думает долго, а места для проверки незнакомцев всего четыре.
            free();
            timeout.CancelAfter(90_000);
            if (await AskAsync(door, new(hello.Name, from, Pairing.Digits(clientNonce, nonce, door.CertificateHash), hello.Request == BridgeRequest.PairOffer), timeout.Token) is not { } yes) return;
            if (!yes) { await Refuse(BridgeAnswer.Declined); return; }
            string secret = BridgeCode.NewSecret();
            var peer = new BridgePeer { Id = hello.Id, Name = BridgeBeacon.CleanName(hello.Name), Address = from, Secret = secret };
            if (hello.Request == BridgeRequest.Pair) _config.Trust(peer); else Remember(peer);
            _owner.SettingsChanged();
            await door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(BridgeAnswer.Ok, secret), timeout.Token);
            // Закрывает подключившийся: иначе ответ мог бы потеряться вместе с соединением.
            await Task.Delay(1000);
        }
        finally { Volatile.Write(ref _asking, 0); }
    }

    /// <summary>null — та сторона передумала или время вышло.</summary>
    private async Task<bool?> AskAsync(BridgeDoor door, PairRequest request, CancellationToken cancel)
    {
        string from = request.Address;
        Log.Info($"Мост: знакомство с {from}, жду решения.");
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var gone = door.WaitForCloseAsync(asking.Token);
        var answer = _owner.ConfirmAsync(request with { Name = BridgeBeacon.CleanName(request.Name) }, asking.Token);
        if (await Task.WhenAny(gone, answer) == gone && !answer.IsCompleted) { asking.Cancel(); await answer; Log.Info($"Мост: {from} отменил просьбу или время вышло."); return null; }
        bool yes = await answer;
        if (!yes) _declined[from] = DateTime.UtcNow.AddSeconds(30);
        Log.Info($"Мост: {from} {(yes ? "разрешено" : "отказано")}.");
        return yes;
    }

    /// <summary>Запоминает, чьи очки можно брать. Выбранный компьютер при этом не меняется.</summary>
    private void Remember(BridgePeer peer)
    {
        peer.CallsBack = true;
        // Прежняя запись о том же компьютере могла быть сделана по коду и не знать его номера.
        bool Same(BridgePeer p) => p.Id == peer.Id || p.Id.Length == 0 && p.Address == peer.Address;
        var known = _config.Known;
        _config.Known = known.Any(Same) ? [.. known.Select(p => Same(p) ? peer : p).DistinctBy(p => (p.Id, p.Id.Length > 0 ? "" : p.Address))] : [.. known, peer];
    }

    // ───────────── Отдать очки самому ─────────────

    /// <summary>
    /// Подключается к другому компьютеру и отдаёт ему очки. Нужны только исходящие соединения, поэтому работает и там,
    /// где входящие запрещены правилами организации.
    /// </summary>
    /// <param name="mine">Нажал человек здесь; иначе это ответ на просьбу оттуда.</param>
    /// <param name="digits">Цифры для сверки, если решают на том компьютере.</param>
    public async Task OfferAsync(BridgeDevice device, bool mine, Action<string>? digits, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _cancel.Token);
        try
        {
            // По адресу, введённому вручную, номер компьютера ещё неизвестен: узнаём знакомого по адресу.
            if (_config.Trusted.FirstOrDefault(p => device.Id.Length > 0 ? p.Id == device.Id : device.Addresses.Contains(p.Address)) is { } known && await TryOfferAsync(device, known.Secret, mine, stop.Token)) return;
            string secret = await PairOfferAsync(device, mine, digits, stop.Token);
            if (!await TryOfferAsync(device, secret, mine, stop.Token)) throw new BridgeRefusedException(BridgeAnswer.Unknown);
        }
        catch (Exception e) when (e is SocketException || e is OperationCanceledException && !stop.IsCancellationRequested)
        {
            throw new BridgeUnreachableException(await Task.Run(() => _platform.Explain(device.Addresses, e)), e);
        }
    }

    private BridgeHello Me(BridgeRequest request, bool mine) => new(request, _config.Id, DisplayName(_config), mine);

    /// <returns>false — тот компьютер не знает нашего секрета, надо познакомиться.</returns>
    private async Task<bool> TryOfferAsync(BridgeDevice device, string secret, bool mine, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(25_000);
        using var door = await BridgeDoor.OpenAsync(device.Addresses, device.Port, limit.Token);
        await door.SendAsync(BridgeCode.Proof(secret, "offer", door.CertificateHash), Me(BridgeRequest.Offer, mine), limit.Token);
        var (proof, welcome) = await door.ReceiveAsync<BridgeWelcome>(limit.Token);
        if (welcome.Answer == BridgeAnswer.Unknown) return false;
        if (welcome.Answer != BridgeAnswer.Ok) throw new BridgeRefusedException(welcome.Answer);
        // До этой проверки просьбе не верим: визитку мог прислать кто угодно.
        if (!CryptographicOperations.FixedTimeEquals(proof, BridgeCode.Proof(secret, "offer accepted", door.CertificateHash))) throw new AuthenticationException("Тот компьютер не подтвердил, что это он.");
        string id = device.Id.Length > 0 ? device.Id : welcome.Id;
        bool give = await MayGiveAsync(mine || welcome.Take, id);
        await door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(give ? BridgeAnswer.Ok : BridgeAnswer.Busy), limit.Token);
        if (!give) throw new BridgeRefusedException(BridgeAnswer.Busy);
        Adopt(door.ToConnection(), id, welcome.Name);
        return true;
    }

    private async Task<string> PairOfferAsync(BridgeDevice device, bool mine, Action<string>? digits, CancellationToken cancel)
    {
        string to = device.Addresses.FirstOrDefault() ?? "";
        if (!mine && _declined.TryGetValue(to, out var until) && DateTime.UtcNow < until) throw new BridgeRefusedException(BridgeAnswer.Declined);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(95_000);
        using var door = await BridgeDoor.OpenAsync(device.Addresses, device.Port, limit.Token);
        byte[] nonce = RandomNumberGenerator.GetBytes(BridgeDoor.BlockSize);
        await door.SendAsync(Pairing.Commit(nonce), Me(BridgeRequest.PairOffer, mine), limit.Token);
        var (theirs, welcome) = await door.ReceiveAsync<BridgeWelcome>(limit.Token);
        // Разрешение отдать очки даёт только человек за этим компьютером: своей кнопкой или ответом на вопрос.
        if (welcome.Answer != BridgeAnswer.Confirm && !(mine && welcome.Answer == BridgeAnswer.Asking)) throw new BridgeRefusedException(welcome.Answer == BridgeAnswer.Asking ? BridgeAnswer.Declined : welcome.Answer);
        string number = Pairing.Digits(nonce, theirs, door.CertificateHash), secret;
        if (welcome.Answer == BridgeAnswer.Asking)
        {
            await door.SendAsync(nonce, Me(BridgeRequest.PairOffer, mine), limit.Token);
            digits?.Invoke(number);
            BridgeWelcome answer;
            try { (_, answer) = await door.ReceiveAsync<BridgeWelcome>(limit.Token); }
            catch (IOException) { throw new BridgeRefusedException(BridgeAnswer.Declined); }
            if (answer.Answer != BridgeAnswer.Ok || !BridgeCode.IsSecret(answer.Secret)) throw new BridgeRefusedException(BridgeAnswer.Declined);
            secret = answer.Secret;
        }
        else
        {
            if (Interlocked.Exchange(ref _asking, 1) == 1) throw new BridgeRefusedException(BridgeAnswer.Busy);
            try
            {
                await door.SendAsync(nonce, Me(BridgeRequest.PairOffer, mine), limit.Token);
                bool yes = await AskAsync(door, new(welcome.Name, door.Address, number), limit.Token) ?? false;
                secret = yes ? BridgeCode.NewSecret() : "";
                await door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(yes ? BridgeAnswer.Ok : BridgeAnswer.Declined, secret), limit.Token);
                if (!yes) throw new BridgeRefusedException(BridgeAnswer.Declined);
                // Ответ должен дойти раньше, чем закроется соединение.
                await Task.Delay(500, limit.Token);
            }
            finally { Volatile.Write(ref _asking, 0); }
        }
        _config.Trust(new BridgePeer { Id = device.Id.Length > 0 ? device.Id : welcome.Id, Name = BridgeBeacon.CleanName(welcome.Name), Address = door.Address, Port = device.Port, Secret = secret });
        _owner.SettingsChanged();
        return secret;
    }

    // ───────────── Принять чужие очки ─────────────

    private async Task OfferedAsync(BridgeDoor door, byte[] proof, BridgeHello hello, string from, CancellationTokenSource timeout)
    {
        Task Refuse(BridgeAnswer answer) => door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(answer), timeout.Token);
        var wish = _owner.WishFor(hello.Id);
        var peer = _config.Known.FirstOrDefault(p => p.Id == hello.Id);
        if (peer is null || !CryptographicOperations.FixedTimeEquals(proof, BridgeCode.Proof(peer.Secret, "offer", door.CertificateHash))) { await Refuse(BridgeAnswer.Unknown); return; }
        if (wish is null && !(hello.Insist && _owner.CanReceive)) { await Refuse(BridgeAnswer.Busy); return; }
        await door.SendAsync(BridgeCode.Proof(peer.Secret, "offer accepted", door.CertificateHash), Welcome(BridgeAnswer.Ok) with { Take = wish?.Take ?? false }, timeout.Token);
        // Там могут останавливать свой вывод в очки.
        timeout.CancelAfter(20_000);
        var (_, answer) = await door.ReceiveAsync<BridgeWelcome>(timeout.Token);
        if (answer.Answer != BridgeAnswer.Ok) { _owner.Refused(hello.Id, answer.Answer); return; }
        (peer.Name, peer.Address, peer.CallsBack) = (BridgeBeacon.CleanName(hello.Name), from, true);
        _owner.Received(peer, door.ToConnection());
    }

    private async Task PairOfferedAsync(BridgeDoor door, byte[] commit, BridgeHello hello, string from, Action free, CancellationTokenSource timeout)
    {
        // Без просьбы отсюда очки предлагают с того компьютера: решает человек здесь, как при обычном знакомстве.
        if (_owner.WishFor(hello.Id) is not { Digits: { } show } wish)
        {
            if (hello.Insist && _owner.CanReceive) await PairAsync(door, commit, hello, from, free, timeout);
            else
            {
                await door.SendAsync(new byte[BridgeDoor.BlockSize], Welcome(BridgeAnswer.Busy), timeout.Token);
                _owner.Refused(hello.Id, BridgeAnswer.Unknown);
            }
            return;
        }
        byte[] nonce = RandomNumberGenerator.GetBytes(BridgeDoor.BlockSize);
        await door.SendAsync(nonce, Welcome(BridgeAnswer.Confirm), timeout.Token);
        var (clientNonce, _) = await door.ReceiveAsync<BridgeHello>(timeout.Token);
        if (!Pairing.Matches(commit, clientNonce)) throw new IOException("Знакомство нарушено: число не совпало с обещанным.");
        free();
        timeout.CancelAfter(95_000);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, wish.Cancel);
        show(Pairing.Digits(clientNonce, nonce, door.CertificateHash));
        BridgeWelcome answer;
        try { (_, answer) = await door.ReceiveAsync<BridgeWelcome>(waiting.Token); }
        catch (IOException) { answer = Welcome(BridgeAnswer.Declined); }
        if (answer.Answer != BridgeAnswer.Ok || !BridgeCode.IsSecret(answer.Secret)) { _owner.Refused(hello.Id, BridgeAnswer.Declined); return; }
        Remember(new BridgePeer { Id = hello.Id, Name = BridgeBeacon.CleanName(hello.Name), Address = from, Secret = answer.Secret });
        _owner.SettingsChanged();
    }

    private volatile string _audio = "";

    private void ReceiveLoop(BridgeConnection c)
    {
        IHostAudio? audio = null;
        var audioRetry = DateTime.MinValue;
        try
        {
            while (ReferenceEquals(_client, c))
            {
                var packet = c.Receive();
                if (packet.Type == BridgeMessage.VideoFrame && _viewer is { } v && packet.Length > Marshal.SizeOf<FrameMeta>()) { v.Push(packet); continue; }
                using (packet)
                    switch (packet.Type)
                    {
                        case BridgeMessage.HidRequest when packet.Length >= 4:
                            ushort sequence = MemoryMarshal.Read<ushort>(packet.Data), id = MemoryMarshal.Read<ushort>(packet.Data[2..]);
                            _ = AnswerAsync(c, sequence, id, packet.Data[4..].ToArray());
                            break;
                        case BridgeMessage.Layout when _viewer is { } l: l.Layout(packet.Data.ToArray()); break;
                        case BridgeMessage.Remote: RemoteReceived?.Invoke(packet.Data.ToArray()); break;
                        case BridgeMessage.TraceRequest when packet.Length == 0:
                            if (Interlocked.CompareExchange(ref _tracing, 1, 0) == 0) _ = ReplyTraceAsync(c);
                            break;
                        case BridgeMessage.VideoStart: OpenViewer(c, packet.Read<BridgeVideo>()); break;
                        case BridgeMessage.VideoStop: CloseViewer(); audio?.Dispose(); audio = null; _audio = ""; break;
                        case BridgeMessage.AudioStop: audio?.Dispose(); audio = null; _audio = ""; break;
                        case BridgeMessage.AudioFrame when _viewer is not null && packet.Length == AudioMix.Chunk * 2:
                            try
                            {
                                if (audio is null)
                                {
                                    if (DateTime.UtcNow < audioRetry) break;
                                    audioRetry = DateTime.UtcNow.AddSeconds(5);
                                    if ((audio = _platform.OpenAudio()) is null) break;
                                    _audio = audio.Name;
                                    Log.Info($"Мост: звук с другого компьютера играет в «{audio.Name}».");
                                }
                                audio.Play(MemoryMarshal.Cast<byte, short>(packet.Data).ToArray(), AudioMix.Chunk);
                            }
                            catch (Exception e) { Log.Warn($"Мост: звук остановлен: {e.Message}"); audio?.Dispose(); audio = null; _audio = ""; }
                            break;
                        case BridgeMessage.Hidden when packet.Length == 1 && _viewer is { } h: h.Hidden = packet.Data[0] != 0; break;
                    }
            }
        }
        catch (Exception e) when (BridgeConnection.IsLinkError(e) || e is ArgumentException) { if (!_cancel.IsCancellationRequested && ReferenceEquals(_client, c)) Log.Warn($"Мост: связь прервана: {e.Message}"); }
        audio?.Dispose();
        _audio = "";
        // Тот компьютер мог пропасть посреди режима: кнопки снова принадлежат здешней системе.
        _ = _glasses()?.HoldButtonsAsync(false);
        c.Dispose();
        lock (_gate) { if (!ReferenceEquals(_client, c)) return; _client = null; }
        CloseViewer();
        SetStatus(Waiting);
    }

    private int _tracing;
    private async Task ReplyTraceAsync(BridgeConnection c)
    {
        try
        {
            byte[] data = [];
            try
            {
                if (_viewer is { } viewer) data = await viewer.CaptureTraceAsync().WaitAsync(TimeSpan.FromSeconds(16));
            }
            catch (Exception e) { Log.Warn($"Диагностика показа: {e.GetType().Name}"); }
            if (ReferenceEquals(_client, c)) TrySend(c, () => c.Send(BridgeMessage.TraceResult, data.AsSpan()));
        }
        finally { Volatile.Write(ref _tracing, 0); }
    }

    private async Task AnswerAsync(BridgeConnection c, ushort sequence, ushort id, byte[] payload)
    {
        VitureFrame? reply = null;
        // Нулевой номер — ответа не ждут: возврат настройки после нажатия кнопки не должен стоять в очереди.
        if (sequence == 0)
        {
            if (VitureProtocol.IsKnownRequest(id) && payload.Length is > 0 and <= VitureProtocol.ReportSize - VitureProtocol.HeaderSize && _glasses() is { } now) await now.PostAsync(id, payload);
            return;
        }
        if (_glasses() is { } g)
        {
            if (id == Recalibrate) g.Recalibrate();
            else if (id == HoldButtons && payload.Length == 1) { await g.HoldButtonsAsync(payload[0] != 0); reply = new VitureFrame(0, [0]); }
            else if (id == Adjust && payload.Length == 8)
                reply = new VitureFrame(0, [(byte)(await g.AdjustAsync(new(MemoryMarshal.Read<float>(payload), MemoryMarshal.Read<float>(payload.AsSpan(4)))) ? 0 : 1)]);
            else if (id == VitureProtocol.ImuControl && payload is [2, var rate]) reply = new VitureFrame(0, [(byte)(await g.StartImuAsync(rate) ? 0 : 1)]);
            // Закрепление в очках сейчас работает на человека: компьютеру отвечаем, что всё выключено, и ничего не меняем.
            else if (_platform.NativeAnchor && id is VitureProtocol.SetDof or VitureProtocol.GetDof) reply = new VitureFrame(0, [0]);
            else if (VitureProtocol.IsKnownRequest(id) && payload.Length <= VitureProtocol.ReportSize - VitureProtocol.HeaderSize) reply = await g.RequestAsync(id, payload);
            else Log.Warn($"Мост: команда 0x{id:X4} не из списка разрешённых.");
        }
        var head = new byte[5];
        MemoryMarshal.Write(head, in sequence);
        head[2] = (byte)(reply is null ? 0 : 1);
        ushort message = reply?.MessageId ?? 0;
        MemoryMarshal.Write(head.AsSpan(3), in message);
        TrySend(c, () => c.Send(BridgeMessage.HidReply, head, reply?.Payload));
    }

    private static void TrySend(BridgeConnection c, Action send)
    {
        try { send(); }
        catch (Exception e) when (BridgeConnection.IsLinkError(e)) { c.Dispose(); }
    }

    private void OpenViewer(BridgeConnection c, BridgeVideo format)
    {
        CloseViewer();
        if (_display is not { } display) return;
        if (format.Width is < 64 or > 4096 || format.Height is < 64 or > 2304 || format.Hz is < 24 or > 500) return;
        var viewer = _platform.OpenViewer(display, format, _tracker, tag => TrySend(c, () => c.Send(BridgeMessage.VideoAck, tag)));
        viewer.Failed += e =>
        {
            _error = e.Message;
            // Новое поколение дисплея заставит рисующий компьютер начать поток заново.
            Interlocked.Increment(ref _generation);
        };
        _error = "";
        _viewer = viewer;
        Changed?.Invoke();
    }

    private void CloseViewer() => Interlocked.Exchange(ref _viewer, null)?.Dispose();

    /// <summary>250 раз в секунду отправляет позу, дважды в секунду — состояние, раз в секунду ищет дисплей очков.</summary>
    private void PumpLoop()
    {
        using var timer = _platform.CreateTicker(250);
        for (int tick = 0; !_cancel.IsCancellationRequested; tick++)
        {
            if (_client is null)
            {
                // Без клиента поток спит: частый такт грел бы ноутбук впустую.
                _platform.KeepAwake(false);
                _ = Task.Run(FindDisplay);
                _wake.WaitOne();
                tick = 0;
                if (_cancel.IsCancellationRequested) break;
            }
            timer.Wait();
            if (tick % 250 == 0) _ = Task.Run(FindDisplay);
            var g = _glasses();
            if (!ReferenceEquals(g, _subscribed))
            {
                if (_subscribed is not null) _subscribed.Reported -= OnReported;
                if (g is not null) g.Reported += OnReported;
                _subscribed = g;
            }
            var c = _client;
            if (c is null) continue;
            if (tick % 250 == 0) _platform.KeepAwake(true);
            var pose = _tracker.Update();
            TrySend(c, () =>
            {
                if (pose.Valid) c.Send(BridgeMessage.Pose, new BridgePose { Orientation = pose.Orientation, AngularVelocity = pose.AngularVelocity, AgeSeconds = (float)Stopwatch.GetElapsedTime(pose.Ticks).TotalSeconds });
                if (tick % 125 != 0) return;
                var d = _display;
                var bias = g?.GyroBias ?? default;
                c.Send(BridgeMessage.State, JsonSerializer.SerializeToUtf8Bytes(new BridgeState(g?.ProductId ?? 0, g?.ImuRate ?? 0, g?.ImuRunning ?? false, g?.Temperature ?? 0, g?.BiasReady ?? false,
                    [bias.X, bias.Y, bias.Z], d?.Width ?? 0, d?.Height ?? 0, d?.Hz ?? 0, _generation, _viewer?.Stats?.Fps ?? 0, _error, _viewer?.Stalls ?? 0, _audio, g?.Adjustment is { } own ? [own.YawScale, own.RollDeg] : null, _platform.Atlas, _platform.NativeAnchor)));
            });
        }
        _platform.KeepAwake(false);
    }

    private int _finding;
    private void FindDisplay()
    {
        if (Interlocked.Exchange(ref _finding, 1) == 1) return;
        try
        {
            // Без клиента чужой рабочий стол не трогаем: поиск может переключить режим дисплея.
            var found = _client is null ? null : _platform.FindDisplay();
            if (found == _display) return;
            _display = found;
            Interlocked.Increment(ref _generation);
            Changed?.Invoke();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { _error = e.Message; Log.Error("Мост: дисплей очков", e); }
        finally { Volatile.Write(ref _finding, 0); }
    }

    private void OnReported(ushort id, int value)
    {
        // Кнопка закрепления сейчас принадлежит очкам: компьютер не должен ни отменять выбор, ни менять по ней свой режим.
        if (_platform.NativeAnchor && id == VitureProtocol.ReportDof) return;
        if (_client is { } c) TrySend(c, () => c.Send(BridgeMessage.HidReport, (long)id << 32 | (uint)value));
    }

    private void SetStatus(string text) { Status = text; Log.Info($"Мост: {text}"); Changed?.Invoke(); }

    public void Dispose()
    {
        lock (_gate) { _cancel.Cancel(); }
        _listener.Stop();
        _outbox.Writer.TryComplete();
        Interlocked.Exchange(ref _client, null)?.Dispose();
        CloseViewer();
        _wake.Set();
        _pump.Join(2000);
        if (_subscribed is not null) _subscribed.Reported -= OnReported;
        _certificate.Dispose();
        Log.Info("Мост закрыт.");
    }
}
