using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Bridge;

/// <summary>Этот компьютер как хозяин очков.</summary>
/// <param name="windowed">Показ в окне: для проверок без очков.</param>
public sealed class WindowsHost(Func<DisplayInfo?> findDisplay, bool windowed = false, bool atlas = false, bool native = false) : IHostPlatform
{
    /// <summary>Только для проверки: сам компьютер экраны общего кадра не расставляет, это умеет телефон.</summary>
    public bool Atlas => atlas;
    public bool NativeAnchor => native;

    // Правило только для своей сети и только пока программа работает; порядок важен, см. Firewall.Allow.
    public void AllowIncoming() => Firewall.Allow();
    public (bool Blocked, string Problem) CheckIncoming() => (Firewall.IsBlocked, Firewall.Problem());
    public string Explain(IReadOnlyList<string> addresses, Exception e) => BridgeClient.Explain(addresses, e);

    /// <summary>Адрес у интерфейса с шлюзом, а не у виртуальных адаптеров.</summary>
    public string LocalAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(n => (Interface: n, Ip: n.GetIPProperties()))
        .Where(n => n.Ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
        // Провод быстрее и ровнее Wi-Fi.
        .OrderBy(n => n.Interface.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
        .SelectMany(n => n.Ip.UnicastAddresses).FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "127.0.0.1";

    public HostDisplay? FindDisplay() => findDisplay() is { } d ? new(d.Width, d.Height, d.Hz, d) : null;
    public IBridgeViewer OpenViewer(HostDisplay display, BridgeVideo format, PoseTracker tracker, Action<int> shown) => new BridgeViewer((DisplayInfo)display.Native!, format, windowed, tracker, shown);
    public ITicker CreateTicker(double hz) => new PreciseTimer(hz);
    public void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000003 : 0x80000000);

    public IHostAudio? OpenAudio()
    {
        // Не нашли звук очков — играем туда, куда этот компьютер играет обычно: там могут быть наушники.
        string usual = Wasapi.DefaultOutput();
        return (Wasapi.Glasses() ?? Wasapi.Outputs().FirstOrDefault(o => o.Id == usual)) is { } output ? new Audio(output.Id, output.Name) : null;
    }

    private sealed class Audio(string device, string name) : IHostAudio
    {
        private readonly Wasapi.Player _player = new(device);
        public string Name => name;
        public void Play(short[] samples, int count) => _player.Play(samples, count);
        public void Dispose() => _player.Dispose();
    }

    [DllImport("kernel32")] private static extern uint SetThreadExecutionState(uint flags);
}
