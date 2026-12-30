using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BeastSpace.Core;
using BeastSpace.Platform;
using Vortice.Direct3D11;

namespace BeastSpace.Bridge;

/// <summary>Компьютер, который рисует: видит чужие очки как свои и отправляет им кадры.</summary>
public sealed class BridgeClient : IDisposable
{
    /// <summary>Начало имени дисплея, который на самом деле находится на другом компьютере.</summary>
    public const string DisplayPrefix = "BRIDGE#";
    private readonly BridgeConnection _link;
    private readonly Timer _ping;
    private volatile BridgeVideoStream? _stream;

    public RemoteGlasses? Glasses { get; private set; }
    public DisplayInfo? Display { get; private set; }
    public BridgeState? State { get; private set; }
    public bool Closed { get; private set; }
    public double LatencyMs => _stream?.LatencyMs ?? 0;
    /// <summary>Плотность кадра, см. BridgeConfig.Detail. Действует со следующего начала показа.</summary>
    public double Detail { get; set; } = 1;
    /// <summary>Самый долгий путь кадра с прошлого вызова: средняя задержка рывков не показывает.</summary>
    public double TakeWorstMs() => _stream?.TakeWorstMs() ?? 0;
    public string Remote => _link.Remote;
    public event Action? Changed;
    /// <summary>Мышь, клавиатура и указка телефона; из сетевого потока.</summary>
    public event Action<RemoteInput>? Input;
    /// <summary>Настройка с пульта телефона; из сетевого потока.</summary>
    public event Action<RemoteCommand>? Command;
    /// <summary>Поток видео, Мбит/с. Действует со следующего начала показа.</summary>
    public int Bitrate { get; set; }

    public void SendRemote(RemoteState state)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(state);
        _ = Task.Run(() => Send(() => _link.Send(BridgeMessage.Remote, data.AsSpan())));
    }

    private BridgeClient(BridgeConnection link, int bitrate)
    {
        _link = link;
        Bitrate = bitrate;
        new Thread(ReceiveLoop) { IsBackground = true, Name = "Мост: приём", Priority = ThreadPriority.Highest }.Start();
        _ping = new Timer(_ => Send(() => _link.Send(BridgeMessage.Ping, [])), null, 1000, 1000);
        Log.Info($"Мост: подключён к {link.Remote}.");
    }

    /// <param name="peer">После успешного подключения в нём обновляются номер, имя и адрес.</param>
    public static async Task<BridgeClient> ConnectAsync(BridgePeer peer, IReadOnlyList<string> addresses, int port, BridgeHello me, int bitrate)
    {
        // Тот компьютер перед ответом может останавливать свой вывод в очки.
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(me.Request == BridgeRequest.Take ? 25 : 10));
        try
        {
            var (link, host) = await BridgeConnection.ConnectAsync(addresses, port, peer.Secret, me, cancel.Token);
            if (BridgeBeacon.IsId(host.Id)) peer.Id = host.Id;
            (peer.Name, peer.Port, peer.Address) = (BridgeBeacon.CleanName(host.Name), port, link.Remote[..link.Remote.LastIndexOf(':')]);
            return new BridgeClient(link, bitrate);
        }
        catch (Exception e) when (e is OperationCanceledException or System.Net.Sockets.SocketException)
        {
            throw new BridgeUnreachableException(await Task.Run(() => Explain(addresses, e)), e);
        }
    }

    /// <summary>Очки пришли сами: тот компьютер подключился сюда.</summary>
    public static BridgeClient Accept(BridgeConnection link, int bitrate) => new(link, bitrate);

    internal static string Explain(IReadOnlyList<string> addresses, Exception e)
    {
        string host = addresses.Count > 0 ? addresses[0] : "";
        if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused })
            return $"Компьютер {host} в сети, но BeastSpace на нём не запущен или скрыт от других компьютеров.";
        // На запрос адреса компьютер отвечает, даже когда брандмауэр отбрасывает всё остальное.
        var mac = new byte[8];
        int length = mac.Length;
        bool present = System.Net.IPAddress.TryParse(host, out var ip) && SendARP(BitConverter.ToUInt32(ip.GetAddressBytes()), 0, mac, ref length) == 0 && length > 0;
        return present
            ? $"Компьютер {host} в сети, но не принимает подключение: BeastSpace там не запущен или входящие закрыты брандмауэром."
            : $"Компьютера {host} нет в этой сети. Проверьте, что он включён и подключён к той же сети.";
    }

    [DllImport("iphlpapi")] private static extern int SendARP(uint destination, uint source, byte[] mac, ref int length);

    internal bool Send(Action send)
    {
        if (Closed) return false;
        try { send(); return true; }
        catch (Exception e) when (BridgeConnection.IsLinkError(e)) { _link.Dispose(); return false; }
    }

    internal BridgeConnection Link => _link;
    private TaskCompletionSource<byte[]>? _trace;

    public async Task<byte[]> CaptureTraceAsync()
    {
        var request = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _trace, request, null) != null) throw new InvalidOperationException("Замер уже идёт.");
        try
        {
            if (!Send(() => _link.Send(BridgeMessage.TraceRequest, []))) throw new IOException("Нет соединения.");
            var data = await request.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (data.Length == 0) throw new IOException("Нет кадров. Проверьте вывод и версию на ноутбуке.");
            return data;
        }
        catch (TimeoutException) { throw new IOException("Нет ответа. Обновите BeastSpace на ноутбуке до 0.9.7 или новее."); }
        finally { Interlocked.CompareExchange(ref _trace, null, request); }
    }

    public BridgeVideoStream OpenVideo(ID3D11Device device, ID3D11DeviceContext context, int width, int height, int hz) =>
        _stream = new BridgeVideoStream(this, device, context, new BridgeVideo { Width = width, Height = height, Hz = hz }, Bitrate);

    private void ReceiveLoop()
    {
        try
        {
            while (true)
            {
                using var packet = _link.Receive();
                switch (packet.Type)
                {
                    case BridgeMessage.Input: if (RemoteInput.Parse(packet.Data) is { } input) Input?.Invoke(input); break;
                    case BridgeMessage.Command: if (JsonSerializer.Deserialize<RemoteCommand>(packet.Data) is { Op: not null } command) Command?.Invoke(command); break;
                    case BridgeMessage.PhoneLog: SavePhoneLog(packet.Data); break;
                    case BridgeMessage.TraceResult: _trace?.TrySetResult(packet.Data.ToArray()); break;
                    case BridgeMessage.Pose: Glasses?.SetPose(packet.Read<BridgePose>()); break;
                    case BridgeMessage.VideoAck: _stream?.Acknowledge(packet.Read<int>()); break;
                    case BridgeMessage.HidReply when packet.Length >= 5: Glasses?.SetReply(packet.Data); break;
                    case BridgeMessage.HidReport: long report = packet.Read<long>(); Glasses?.SetReport((ushort)(report >> 32), (int)(uint)report); break;
                    case BridgeMessage.State: if (JsonSerializer.Deserialize<BridgeState>(packet.Data) is { } s) SetState(s); break;
                }
            }
        }
        catch (Exception e)
        {
            if (!Closed) Log.Warn($"Мост: связь с компьютером очков прервана: {e.Message}");
        }
        Closed = true;
        _trace?.TrySetCanceled();
        _ping.Dispose();
        _link.Dispose();
        Display = null;
        var g = Glasses;
        Glasses = null;
        g?.Close();
        Changed?.Invoke();
    }

    /// <summary>Журнал телефона с очками: по нему видно, почему там не нашлись очки или не открылось окно.</summary>
    private static void SavePhoneLog(ReadOnlySpan<byte> data)
    {
        try
        {
            string path = Path.Combine(Log.Folder, "phone-log.txt");
            if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Move(path, path + ".old", true);
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            file.Write(data);
            file.Write("\n"u8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn($"Журнал телефона не сохранён: {e.Message}"); }
    }

    private void SetState(BridgeState s)
    {
        var old = State;
        State = s;
        if (s.ProductId == 0) { var g = Glasses; Glasses = null; g?.Close(); }
        else if (Glasses is null) Glasses = new RemoteGlasses(this, s.ProductId);
        Glasses?.SetState(s);
        if (old is not null && (old.Width, old.Height, old.Hz, old.Generation, old.ProductId) == (s.Width, s.Height, s.Hz, s.Generation, s.ProductId)) return;
        // Координаты вне рабочего стола: курсор на такой дисплей попасть не может.
        Display = s.Width == 0 ? null : new DisplayInfo($"{DisplayPrefix}{s.Generation}", "VITURE Beast через мост", "", -1_000_000, -1_000_000, s.Width, s.Height, s.Hz, false, false, 1);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Closed = true;
        _link.Dispose();
    }
}

/// <summary>Очки на другом компьютере.</summary>
public sealed class RemoteGlasses(BridgeClient client, int productId) : GlassesLink
{
    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<VitureFrame?>> _waiting = new();
    private readonly Lock _gate = new();
    private HeadPose _pose;
    private BridgeState? _state;
    private int _sequence;
    private volatile bool _closed;

    public override int ProductId => productId;
    public override double ImuRate => _state?.ImuRate ?? 0;
    public override bool ImuRunning => _state?.ImuRunning ?? false;
    public override float Temperature => _state?.Temperature ?? 0;
    public override bool BiasReady => _state?.BiasReady ?? false;
    public override Vector3 GyroBias => _state is { Bias: [var x, var y, var z] } ? new(x, y, z) : default;
    public override HeadPose Pose { get { lock (_gate) return _pose; } }

    internal void SetPose(in BridgePose p)
    {
        long ticks = Stopwatch.GetTimestamp() - (long)(Math.Clamp(p.AgeSeconds, 0, 0.1f) * Stopwatch.Frequency);
        lock (_gate) _pose = new HeadPose(p.Orientation, p.AngularVelocity, ticks, true);
    }
    internal void SetState(BridgeState s) => _state = s;
    internal void SetReport(ushort id, int value) => OnReported(id, value);
    internal void SetReply(ReadOnlySpan<byte> data)
    {
        if (!_waiting.TryRemove(MemoryMarshal.Read<ushort>(data), out var tcs)) return;
        tcs.TrySetResult(data[2] == 0 ? null : new VitureFrame(MemoryMarshal.Read<ushort>(data[3..]), data[5..].ToArray()));
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        lock (_gate) _pose = default;
        foreach (var w in _waiting.Values) w.TrySetResult(null);
        OnDisconnected();
    }

    public override async Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800)
    {
        if (_closed) return null;
        ushort sequence = (ushort)Interlocked.Increment(ref _sequence);
        // Ноль занят командами без ответа.
        if (sequence == 0) sequence = (ushort)Interlocked.Increment(ref _sequence);
        var tcs = new TaskCompletionSource<VitureFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[sequence] = tcs;
        var data = new byte[4 + payload.Length];
        MemoryMarshal.Write(data, in sequence);
        MemoryMarshal.Write(data.AsSpan(2), in id);
        payload.CopyTo(data, 4);
        try
        {
            // Отправка может ждать сеть, поэтому не в потоке интерфейса.
            if (!await Task.Run(() => client.Send(() => client.Link.Send(BridgeMessage.HidRequest, data)))) return null;
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs + 700));
        }
        catch (TimeoutException) { return null; }
        finally { _waiting.TryRemove(sequence, out _); }
    }

    public override Task PostAsync(ushort id, byte[] payload)
    {
        if (_closed) return Task.CompletedTask;
        var data = new byte[4 + payload.Length];
        MemoryMarshal.Write(data.AsSpan(2), in id);
        payload.CopyTo(data, 4);
        return Task.Run(() => client.Send(() => client.Link.Send(BridgeMessage.HidRequest, data)));
    }

    public override Task HoldButtonsAsync(bool on) => RequestAsync(BridgeHost.HoldButtons, [(byte)(on ? 1 : 0)]);

    public override async Task<bool> StartImuAsync(int rateCode) =>
        // Хозяин сам снижает частоту, если прошивка отказала: на это нужно больше времени.
        await RequestAsync(VitureProtocol.ImuControl, [2, (byte)rateCode], 5000) is { Status: 0 };

    public override void Recalibrate() => _ = RequestAsync(BridgeHost.Recalibrate, []);
    public override SensorAdjustment? Adjustment => _state?.Adjust is [var scale, var roll] ? new(scale, roll) : null;
    public override async Task<bool> AdjustAsync(SensorAdjustment a)
    {
        var data = new byte[8];
        MemoryMarshal.Write(data, a.YawScale);
        MemoryMarshal.Write(data.AsSpan(4), a.RollDeg);
        return await RequestAsync(BridgeHost.Adjust, data) is { Status: 0 };
    }
    public override void Dispose() => Close();
}

/// <summary>Поток кадров к очкам. Не больше четырёх кадров в пути: очередь превратилась бы в задержку.</summary>
public sealed class BridgeVideoStream : IDisposable
{
    private const int MaxInFlight = 4;
    private readonly BridgeClient _client;
    private readonly VideoEncoder _encoder;
    private readonly ConcurrentDictionary<int, (FrameMeta Meta, long Sent)> _flying = new();
    private readonly AutoResetEvent _wake = new(false);
    private volatile Exception? _error;
    private double _latency, _worst;
    private int _tag;
    private bool _hidden;

    /// <summary>От отрисовки кадра здесь до готовности к показу в очках, включая обратный путь подтверждения.</summary>
    public double LatencyMs => Volatile.Read(ref _latency);

    internal double TakeWorstMs() => Interlocked.Exchange(ref _worst, 0);

    internal BridgeVideoStream(BridgeClient client, ID3D11Device device, ID3D11DeviceContext context, BridgeVideo format, int bitrate)
    {
        _client = client;
        client.Send(() => client.Link.Send(BridgeMessage.VideoStart, format));
        _encoder = new VideoEncoder(device, context, format.Width, format.Height, format.Hz, bitrate, OnEncoded);
        _encoder.CanSubmit += () => _wake.Set();
        _encoder.Failed += e => { _error = e; _wake.Set(); };
        Log.Info($"Мост: поток {format.Width}×{format.Height}@{format.Hz}, {bitrate} Мбит/с, {_encoder.Name}.");
    }

    /// <summary>Ждёт, пока кодировщик и сеть смогут принять кадр. false — этот такт лучше пропустить.</summary>
    public bool WaitReady(int ms)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_error is { } e) throw new InvalidOperationException($"Сжатие видео остановилось: {e.Message}", e);
            // Кадр, который хозяин выбросил, подтверждения не получит.
            foreach (var (tag, f) in _flying) if (Stopwatch.GetElapsedTime(f.Sent).TotalSeconds > 1) _flying.TryRemove(tag, out _);
            if (_encoder.Ready && _flying.Count < MaxInFlight) return true;
            int left = ms - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (left <= 0 || _client.Closed) return false;
            _wake.WaitOne(left);
        }
    }

    public void SetHidden(bool hidden)
    {
        if (_hidden == hidden) return;
        _hidden = hidden;
        _client.Send(() => _client.Link.Send(BridgeMessage.Hidden, [(byte)(hidden ? 1 : 0)]));
    }

    /// <summary>Расстановка для следующих кадров общего вида; уходит по той же связи раньше них.</summary>
    public void SendLayout(AtlasLayout layout)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(layout with { FromTag = _tag + 1 });
        _client.Send(() => _client.Link.Send(BridgeMessage.Layout, data));
    }

    public void Submit(ID3D11Texture2D frame, FrameMeta meta)
    {
        meta.Tag = ++_tag;
        _flying[meta.Tag] = (meta, Stopwatch.GetTimestamp());
        _encoder.Submit(frame, meta.Tag);
    }

    private void OnEncoded(int tag, ReadOnlySpan<byte> data)
    {
        if (!_flying.TryGetValue(tag, out var f) || _client.Closed) return;
        try { _client.Link.Send(BridgeMessage.VideoFrame, MemoryMarshal.AsBytes(new ReadOnlySpan<FrameMeta>(in f.Meta)), data); }
        catch (Exception e) when (BridgeConnection.IsLinkError(e)) { _client.Link.Dispose(); }
    }

    internal void Acknowledge(int tag)
    {
        if (!_flying.TryRemove(tag, out var f)) return;
        double ms = Stopwatch.GetElapsedTime(f.Sent).TotalMilliseconds;
        Volatile.Write(ref _latency, _latency == 0 ? ms : _latency + (ms - _latency) * 0.05);
        if (ms > Volatile.Read(ref _worst)) Volatile.Write(ref _worst, ms);
        _wake.Set();
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _client.Send(() => _client.Link.Send(BridgeMessage.VideoStop, []));
    }
}
