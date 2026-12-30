using BeastSpace.Bridge;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

/// <summary>Путь пульта целиком: телефон подключается по введённому адресу, ввод идёт туда, состояние — обратно.</summary>
public class RemoteLinkTests
{
    private sealed class Owner : IBridgeOwner
    {
        public readonly TaskCompletionSource<BridgeConnection> Link = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked;
        public Task<bool> ConfirmAsync(PairRequest request, CancellationToken cancel) { Asked++; return Task.FromResult(true); }
        public Task<bool> GiveGlassesAsync(bool insist) => Task.FromResult(true);
        public void SettingsChanged() { }
        public BridgeWish? WishFor(string id) => null;
        public bool CanReceive => true;
        public void Received(BridgePeer peer, BridgeConnection link) => Link.TrySetResult(link);
        public void Refused(string id, BridgeAnswer answer) { }
    }

    private sealed class Platform : IHostPlatform
    {
        public void AllowIncoming() { }
        public (bool Blocked, string Problem) CheckIncoming() => (false, "");
        public string LocalAddress() => "127.0.0.1";
        public string Explain(IReadOnlyList<string> addresses, Exception e) => e.Message;
        public HostDisplay? FindDisplay() => null;
        public IBridgeViewer OpenViewer(HostDisplay display, BridgeVideo format, PoseTracker tracker, Action<int> shown) => throw new NotSupportedException();
        public IHostAudio? OpenAudio() => null;
        public ITicker CreateTicker(double hz) => new Tick();
        public void KeepAwake(bool on) { }
        private sealed class Tick : ITicker { public void Wait() => Thread.Sleep(4); public void Dispose() { } }
    }

    private static BridgeHost Host(Owner owner)
    {
        var config = new BridgeConfig { Port = 0 };
        config.Normalize();
        config.Port = 52000 + Random.Shared.Next(8000);
        return new BridgeHost(config, owner, () => null, new Platform());
    }

    [Fact]
    public async Task PhoneControlsComputerFoundByAddress()
    {
        var cancel = TestContext.Current.CancellationToken;
        Owner atPhone = new(), atComputer = new();
        using var phone = Host(atPhone);
        using var computer = Host(atComputer);
        // Номер компьютера неизвестен: введён только адрес.
        var typed = new BridgeDevice("", "", "0.10.0", BridgeConfig.Protocol, computer.Port, false, false, false, ["127.0.0.1"]);

        await phone.OfferAsync(typed, true, _ => { }, cancel);
        var link = await atComputer.Link.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
        Assert.Equal(1, atComputer.Asked);
        Assert.NotNull(phone.Client);
        Assert.NotEqual("", phone.ClientId);

        var state = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.RemoteReceived += state.SetResult;
        link.Send(BridgeMessage.Remote, "{}"u8);
        Assert.Equal("{}"u8.ToArray(), await state.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel));

        var sent = new RemoteInput(InputKind.Text, Text: "привет");
        phone.Send(BridgeMessage.Input, sent.Pack());
        var got = await Task.Run(() =>
        {
            while (true)
            {
                using var packet = link.Receive();
                if (packet.Type == BridgeMessage.Input) return RemoteInput.Parse(packet.Data);
            }
        }, cancel).WaitAsync(TimeSpan.FromSeconds(10), cancel);
        Assert.Equal(sent, got);

        // Второе подключение по тому же адресу уже не спрашивает человека.
        link.Dispose();
        await phone.OfferAsync(typed, true, _ => { }, cancel);
        Assert.Equal(1, atComputer.Asked);
    }
}
