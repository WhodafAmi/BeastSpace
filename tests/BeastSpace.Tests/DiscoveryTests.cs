using System.Net;
using System.Text;
using System.Text.Json;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class DiscoveryTests
{
    private static readonly DateTime Now = new(2026, 1, 1);
    private static BridgeBeacon Beacon(string name, bool glasses = false, int port = 47800, string? id = null) =>
        new(BridgeBeacon.AppName, BridgeConfig.Protocol, id ?? BridgeBeacon.NewId(), name, "0.5.0", port, glasses, false, true, true);

    [Fact]
    public void Beacon_survives_the_network()
    {
        var b = Beacon("Ноут", true);
        Assert.Equal(b, BridgeBeacon.Parse(b.Pack()));
    }

    [Fact]
    public void Request_to_call_back_travels_and_old_versions_have_none()
    {
        var b = Beacon("ПК") with { Call = BridgeBeacon.NewId() };
        Assert.Equal(b.Call, BridgeBeacon.Parse(b.Pack())!.Call);
        string old = Encoding.UTF8.GetString((b with { Call = null }).Pack()).Replace(",\"Call\":null", "");
        Assert.Null(BridgeBeacon.Parse(Encoding.UTF8.GetBytes(old))!.Call);
    }

    [Fact]
    public void Foreign_and_broken_packets_are_ignored()
    {
        var b = Beacon("x");
        Assert.Null(BridgeBeacon.Parse([]));
        Assert.Null(BridgeBeacon.Parse("мусор"u8));
        Assert.Null(BridgeBeacon.Parse("null"u8));
        Assert.Null(BridgeBeacon.Parse("{\"App\":\"BeastSpace\"}"u8));
        Assert.Null(BridgeBeacon.Parse((b with { App = "Другая" }).Pack()));
        Assert.Null(BridgeBeacon.Parse((b with { Id = "../../x" }).Pack()));
        Assert.Null(BridgeBeacon.Parse((b with { Port = 70000 }).Pack()));
        Assert.Null(BridgeBeacon.Parse((b with { Name = new string('я', 2000) }).Pack()));
    }

    [Fact]
    public void Name_from_the_network_is_made_safe()
    {
        var parsed = BridgeBeacon.Parse((Beacon("x") with { Name = " Ноут\r\n\u202Eтекст" + new string('a', 60) }).Pack())!;
        Assert.StartsWith("Ноуттекст", parsed.Name);
        Assert.Equal(40, parsed.Name.Length);
    }

    [Fact]
    public void One_computer_with_two_addresses_is_one_row_and_wire_goes_first()
    {
        var list = new DeviceList();
        var b = Beacon("Ноут", true);
        Assert.True(list.Apply(b, "192.168.1.7", 1, Now));
        Assert.True(list.Apply(b, "192.168.1.5", 0, Now));
        Assert.False(list.Apply(b, "192.168.1.5", 0, Now.AddSeconds(3)));
        // Тот же адрес, услышанный менее точным путём, не ухудшает место.
        Assert.False(list.Apply(b, "192.168.1.5", 2, Now.AddSeconds(3)));
        var d = Assert.Single(list.Snapshot());
        Assert.Equal(["192.168.1.5", "192.168.1.7"], d.Addresses);
    }

    [Fact]
    public void Silent_computer_and_old_address_disappear()
    {
        var list = new DeviceList();
        Assert.False(list.Expire(Now));
        var b = Beacon("Ноут");
        list.Apply(b, "10.0.0.1", 0, Now);
        list.Apply(b, "10.0.0.2", 0, Now.AddSeconds(8));
        Assert.True(list.Expire(Now.AddSeconds(12)));
        Assert.Equal(["10.0.0.2"], Assert.Single(list.Snapshot()).Addresses);
        Assert.True(list.Expire(Now.AddSeconds(30)));
        Assert.Empty(list.Snapshot());
    }

    [Fact]
    public void Goodbye_removes_at_once_and_hidden_computer_never_appears()
    {
        var list = new DeviceList();
        var b = Beacon("Ноут");
        list.Apply(b, "10.0.0.1", 0, Now);
        Assert.True(list.Apply(b with { Port = 0 }, "10.0.0.1", 0, Now));
        Assert.False(list.Apply(b with { Port = 0 }, "10.0.0.1", 0, Now));
        Assert.Empty(list.Snapshot());
    }

    [Fact]
    public void Computers_with_glasses_go_first_and_the_list_is_bounded()
    {
        var list = new DeviceList();
        list.Apply(Beacon("А"), "10.0.0.1", 0, Now);
        list.Apply(Beacon("Я", true), "10.0.0.2", 0, Now);
        Assert.Equal(["Я", "А"], list.Snapshot().Select(d => d.Name));
        for (int i = 0; i < 500; i++) list.Apply(Beacon($"{i}"), "10.0.0.3", 0, Now);
        Assert.Equal(64, list.Snapshot().Count);
    }

    [Fact]
    public void Changed_glasses_state_is_noticed()
    {
        var list = new DeviceList();
        var b = Beacon("Ноут");
        list.Apply(b, "10.0.0.1", 0, Now);
        Assert.True(list.Apply(b with { Glasses = true }, "10.0.0.1", 0, Now));
        Assert.True(list.Apply(b with { Glasses = true, Busy = true }, "10.0.0.1", 0, Now));
    }

    [Theory]
    [InlineData("192.168.1.20", "255.255.255.0", "192.168.1.255", 253)]
    [InlineData("192.168.1.130", "255.255.255.128", "192.168.1.255", 125)]
    [InlineData("172.26.80.1", "255.255.240.0", "172.26.95.255", 0)]
    [InlineData("10.0.0.1", "255.255.255.255", "10.0.0.1", 0)]
    public void Subnet_is_computed(string ip, string mask, string broadcast, int neighbours)
    {
        var (a, m) = (IPAddress.Parse(ip), IPAddress.Parse(mask));
        Assert.Equal(IPAddress.Parse(broadcast), Subnet.Broadcast(a, m));
        var list = Subnet.Neighbours(a, m).ToList();
        Assert.Equal(neighbours, list.Count);
        Assert.DoesNotContain(a, list);
        Assert.DoesNotContain(IPAddress.Parse(broadcast), list);
    }

    [Theory]
    [InlineData("192.168.100.3", true)]
    [InlineData("172.31.0.1", true)]
    [InlineData("169.254.3.3", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    public void Only_private_networks_are_used(string ip, bool ok) => Assert.Equal(ok, Subnet.IsPrivate(IPAddress.Parse(ip)));

    [Fact]
    public void Pairing_digits_match_only_without_a_middleman()
    {
        byte[] client = [1, 2, 3], host = [4, 5, 6], certificate = [7], fake = [8];
        string digits = Pairing.Digits(client, host, certificate);
        Assert.Matches(@"^\d{3} \d{3}$", digits);
        Assert.Equal(digits, Pairing.Digits(client, host, certificate));
        Assert.NotEqual(digits, Pairing.Digits(client, host, fake));
        Assert.True(Pairing.Matches(Pairing.Commit(client), client));
        Assert.False(Pairing.Matches(Pairing.Commit(client), host));
    }

    [Fact]
    public void Code_from_old_version_becomes_a_known_computer()
    {
        var c = JsonSerializer.Deserialize<AppConfig>("{\"Bridge\":{\"UseRemote\":true,\"Share\":true,\"Code\":\"192.168.1.20/ABCD-EFGH-JKMN-PQRS\"}}", ConfigStore.Json)!;
        c.Normalize();
        Assert.Equal(("192.168.1.20", "ABCDEFGHJKMNPQRS", ""), (c.Bridge.Current!.Address, c.Bridge.Current.Secret, c.Bridge.Current.Id));
        Assert.True(c.Bridge.UseRemote);
        Assert.True(c.Bridge.Visible);
        Assert.True(BridgeBeacon.IsId(c.Bridge.Id));
        string saved = JsonSerializer.Serialize(c, ConfigStore.Json);
        Assert.DoesNotContain("\"Code\"", saved);
        var again = JsonSerializer.Deserialize<AppConfig>(saved, ConfigStore.Json)!;
        again.Normalize();
        Assert.Equal((c.Bridge.Id, "192.168.1.20"), (again.Bridge.Id, again.Bridge.Current!.Address));
    }

    [Fact]
    public void Broken_peers_are_dropped_and_nothing_to_use_turns_the_bridge_off()
    {
        var c = JsonSerializer.Deserialize<BridgeConfig>("{\"Id\":\"bad\",\"UseRemote\":true,\"Known\":[null,{\"Address\":null},{\"Address\":\"10.0.0.1\",\"Secret\":\"x\"}],\"Trusted\":null}")!;
        c.Normalize();
        Assert.Empty(c.Known);
        Assert.Empty(c.Trusted);
        Assert.False(c.UseRemote);
    }

    [Fact]
    public void Selected_computer_moves_to_the_front_without_duplicates()
    {
        var c = new BridgeConfig();
        BridgePeer Peer(string id, string address) => new() { Id = id, Address = address, Secret = BridgeCode.NewSecret() };
        var (a, b) = (Peer(BridgeBeacon.NewId(), "10.0.0.1"), Peer(BridgeBeacon.NewId(), "10.0.0.2"));
        c.Select(a);
        c.Select(b);
        Assert.Equal([b, a], c.Known);
        var renewed = Peer(a.Id, "10.0.0.9");
        c.Select(renewed);
        Assert.Equal([renewed, b], c.Known);
        c.Trust(a);
        c.Trust(renewed);
        Assert.Same(renewed, Assert.Single(c.Trusted));
    }

    [Fact]
    public void Report_hides_pairing_secrets()
    {
        string secret = BridgeCode.NewSecret();
        Assert.DoesNotContain(secret, LogReport.Clean($"секрет {secret} конец", "", ""));
    }
}
