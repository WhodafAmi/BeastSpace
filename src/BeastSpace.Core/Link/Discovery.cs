using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Bridge;

/// <summary>Сеть, к которой подключено это устройство.</summary>
public sealed record LocalNetwork(IPAddress Address, IPAddress Mask, int Rank)
{
    public static IEnumerable<LocalNetwork> All() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => new LocalNetwork(a.Address, a.IPv4Mask, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0)));
}

/// <summary>
/// Список компьютеров своей сети, где запущен BeastSpace. Каждые три секунды программа спрашивает всех, кто здесь есть,
/// и отвечает на такие же вопросы.
/// </summary>
public sealed class Discovery : IDisposable
{
    public const int Port = 47800;
    private const int Interval = 3000;
    private sealed record Link(UdpClient Socket, IPAddress Address, IPAddress Mask, int Rank);

    private readonly Func<BridgeBeacon> _me;
    private readonly Func<IEnumerable<LocalNetwork>> _networks;
    private readonly DeviceList _list = new();
    private readonly List<Link> _links = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _loop;
    private UdpClient? _listener;
    private volatile bool _networkChanged = true, _sweep;
    private string _lastError = "";

    public IReadOnlyList<BridgeDevice> Devices { get; private set; } = [];
    /// <summary>Вызывается из фонового потока.</summary>
    public event Action? Changed;

    /// <summary>Другой компьютер просит этот подключиться к нему и отдать очки. Приходит каждые несколько секунд, пока просьба в силе.</summary>
    public event Action<BridgeDevice>? Called;
    private volatile string? _call;

    /// <summary>Просит компьютер подключиться сюда; null — больше не нужно.</summary>
    public void Call(string? id)
    {
        if (_call == id) return;
        _call = id;
        if (id is not null) _wake.Release();
    }

    private BridgeBeacon Card(bool ask) => _me() with { Ask = ask, Call = _call };

    /// <param name="me">Свежая визитка этого компьютера; вызывается из фонового потока.</param>
    /// <param name="networks">Свои сети: адрес, маска и очередь (провод раньше Wi-Fi). null — спросить у .NET.</param>
    public Discovery(Func<BridgeBeacon> me, Func<IEnumerable<LocalNetwork>>? networks = null)
    {
        _me = me;
        _networks = networks ?? LocalNetwork.All;
        if (OperatingSystem.IsWindows()) NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Спрашивает сразу и каждый адрес отдельно: некоторые роутеры не пропускают вопросы «всем» между Wi-Fi и проводом.</summary>
    public void Search() { _sweep = true; _wake.Release(); }

    /// <summary>Рассказывает о себе, не дожидаясь очереди: например, очки только что подключили.</summary>
    public void Announce() => _wake.Release();

    private void OnNetworkChanged(object? sender, EventArgs e) { _networkChanged = true; _wake.Release(); }

    private async Task LoopAsync()
    {
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                if (_listener is null) OpenListener();
                // О смене сети сообщает только Windows; в остальных системах сверяем список сами, это дёшево.
                if (_networkChanged || !OperatingSystem.IsWindows()) { _networkChanged = false; OpenLinks(); }
                bool sweep = _sweep;
                _sweep = false;
                Ask(Card(true), sweep);
                if (_list.Expire(DateTime.UtcNow)) Publish();
            }
            catch (Exception e) when (e is SocketException or NetworkInformationException or ObjectDisposedException) { Complain(e.Message); }
            try { await _wake.WaitAsync(Interval, _cancel.Token); }
            catch (OperationCanceledException) { return; }
            while (_wake.Wait(0)) { }
        }
    }

    private void Complain(string error)
    {
        if (_lastError != error) Log.Warn($"Поиск компьютеров: {error}");
        _lastError = error;
    }

    private void OpenListener()
    {
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            IgnoreResets(socket);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        }
        catch (SocketException e) { socket.Dispose(); Complain($"порт {Port} недоступен ({e.SocketErrorCode})"); return; }
        _listener = socket;
        _ = ReceiveAsync(socket, 2);
    }

    /// <summary>По сокету на каждую сеть: вопрос «всем» Windows иначе отправила бы только в одну.</summary>
    private void OpenLinks()
    {
        var found = _networks().Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && Subnet.IsPrivate(a.Address)).ToList();
        lock (_links)
        {
            foreach (var old in _links.Where(l => !found.Any(f => f.Address.Equals(l.Address))).ToList()) { _links.Remove(old); old.Socket.Dispose(); }
            foreach (var (address, mask, rank) in found.Where(f => _links.All(l => !l.Address.Equals(f.Address))))
            {
                UdpClient? socket = null;
                try
                {
                    socket = new UdpClient(new IPEndPoint(address, 0)) { EnableBroadcast = true };
                    IgnoreResets(socket);
                    _links.Add(new Link(socket, address, mask, rank));
                    _ = ReceiveAsync(socket, rank);
                }
                catch (SocketException) { socket?.Dispose(); }
            }
        }
    }

    /// <summary>Без этого ответ «порт закрыт» от одного компьютера обрывал бы приём от остальных.</summary>
    private static void IgnoreResets(UdpClient socket) { if (OperatingSystem.IsWindows()) socket.Client.IOControl(-1744830452, [0, 0, 0, 0], null); }

    private void Ask(BridgeBeacon me, bool sweep)
    {
        byte[] data = me.Pack();
        lock (_links)
            foreach (var link in _links)
            {
                IEnumerable<IPAddress> targets = [IPAddress.Broadcast, Subnet.Broadcast(link.Address, link.Mask)];
                foreach (var to in (sweep ? targets.Concat(Subnet.Neighbours(link.Address, link.Mask)) : targets).Distinct())
                    try { link.Socket.Send(data, data.Length, new IPEndPoint(to, Port)); }
                    // Сеть пропала между проверкой и отправкой или адрес недоступен: следующий вопрос через три секунды.
                    catch (SocketException) { }
            }
    }

    private async Task ReceiveAsync(UdpClient socket, int rank)
    {
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                var packet = await socket.ReceiveAsync(_cancel.Token);
                if (!Subnet.IsPrivate(packet.RemoteEndPoint.Address) || BridgeBeacon.Parse(packet.Buffer) is not { } beacon) continue;
                var me = Card(false);
                if (beacon.Id == me.Id) continue;
                if (beacon.Ask)
                {
                    byte[] reply = me.Pack();
                    await socket.SendAsync(reply, packet.RemoteEndPoint, _cancel.Token);
                }
                if (_list.Apply(beacon, packet.RemoteEndPoint.Address.ToString(), rank, DateTime.UtcNow)) Publish();
                if (beacon.Call == me.Id && _list.Snapshot().FirstOrDefault(d => d.Id == beacon.Id) is { } caller) Called?.Invoke(caller);
            }
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException) { return; }
            catch (SocketException) { if (_cancel.IsCancellationRequested) return; await Task.Delay(200); }
        }
    }

    private void Publish() { Devices = _list.Snapshot(); Changed?.Invoke(); }

    public void Dispose()
    {
        if (_cancel.IsCancellationRequested) return;
        if (OperatingSystem.IsWindows()) NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        // Прощание: у других компьютеров строка исчезнет сразу, а не через десять секунд.
        try { Ask(_me() with { Port = 0, Ask = false }, false); } catch (ObjectDisposedException) { }
        _cancel.Cancel();
        _listener?.Dispose();
        lock (_links) { foreach (var l in _links) l.Socket.Dispose(); _links.Clear(); }
    }
}
