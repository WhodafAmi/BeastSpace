using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace BeastSpace.Core;

/// <summary>
/// Визитка, которую копии программы шлют друг другу в своей сети. Ей не доверяют: по ней только рисуют список,
/// а право подключиться проверяется отдельно. Port 0 — компьютер больше не принимает подключения.
/// </summary>
/// <param name="Call">Номер компьютера, который просят подключиться самому: визитка доходит и туда, куда входящие соединения закрыты.</param>
public sealed record BridgeBeacon(string App, int Protocol, string Id, string Name, string Version, int Port, bool Glasses, bool Busy, bool Laptop, bool Ask, string? Call = null)
{
    public const string AppName = "BeastSpace";
    private const int MaxLength = 1024, MaxName = 40;

    public byte[] Pack() => JsonSerializer.SerializeToUtf8Bytes(this);

    public static BridgeBeacon? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxLength) return null;
        try
        {
            if (JsonSerializer.Deserialize<BridgeBeacon>(data) is not { App: AppName } b || !IsId(b.Id) || b.Port is < 0 or > 65535) return null;
            return b with { Name = CleanName(b.Name), Version = CleanName(b.Version) };
        }
        catch (JsonException) { return null; }
    }

    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public static bool IsId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitUpper);

    /// <summary>Имя пришло из сети: без управляющих знаков, переводов строк и слишком длинных строк.</summary>
    public static string CleanName(string? name)
    {
        string s = string.Concat((name ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)).Trim();
        return s.Length > MaxName ? s[..MaxName] : s;
    }
}

/// <summary>Компьютер из списка. Адреса — от лучшего к худшему.</summary>
public sealed record BridgeDevice(string Id, string Name, string Version, int Protocol, int Port, bool Glasses, bool Busy, bool Laptop, IReadOnlyList<string> Addresses)
{
    public string Key => string.Join('|', Id, Name, Version, Protocol, Port, Glasses, Busy, Laptop, string.Join(',', Addresses));
}

/// <summary>Кто сейчас в сети. Один компьютер виден по нескольким адресам, но в списке он один.</summary>
public sealed class DeviceList
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(11);
    private const int MaxDevices = 64, MaxAddresses = 8;
    private sealed class Entry { public required BridgeBeacon Beacon; public DateTime Seen; public readonly Dictionary<string, (int Rank, DateTime Seen)> Addresses = []; }
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Lock _gate = new();

    /// <param name="rank">Насколько хорош путь: 0 — провод, 1 — Wi-Fi, больше — неизвестно.</param>
    /// <returns>Изменилось ли то, что видно в списке.</returns>
    public bool Apply(BridgeBeacon beacon, string address, int rank, DateTime now)
    {
        lock (_gate)
        {
            if (beacon.Port == 0) return _entries.Remove(beacon.Id);
            string before = "";
            if (_entries.TryGetValue(beacon.Id, out var e)) before = Describe(e).Key;
            else
            {
                if (_entries.Count >= MaxDevices) return false;
                _entries[beacon.Id] = e = new Entry { Beacon = beacon };
            }
            e.Beacon = beacon;
            e.Seen = now;
            if (e.Addresses.TryGetValue(address, out var known)) rank = Math.Min(rank, known.Rank);
            else if (e.Addresses.Count >= MaxAddresses) return Describe(e).Key != before;
            e.Addresses[address] = (rank, now);
            return Describe(e).Key != before;
        }
    }

    /// <summary>Убирает тех, кто замолчал.</summary>
    public bool Expire(DateTime now)
    {
        lock (_gate)
        {
            bool changed = false;
            foreach (var (id, e) in _entries.ToList())
            {
                if (now - e.Seen > Lifetime) { _entries.Remove(id); changed = true; continue; }
                foreach (var (address, a) in e.Addresses.ToList()) if (now - a.Seen > Lifetime) { e.Addresses.Remove(address); changed = true; }
            }
            return changed;
        }
    }

    /// <summary>Сначала компьютеры с очками, дальше по имени.</summary>
    public IReadOnlyList<BridgeDevice> Snapshot()
    {
        lock (_gate) return [.. _entries.Values.Select(Describe).OrderByDescending(d => d.Glasses).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal)];
    }

    private static BridgeDevice Describe(Entry e) => new(e.Beacon.Id, e.Beacon.Name, e.Beacon.Version, e.Beacon.Protocol, e.Beacon.Port, e.Beacon.Glasses, e.Beacon.Busy, e.Beacon.Laptop,
        [.. e.Addresses.OrderBy(a => a.Value.Rank).ThenBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key)]);
}

public static class Subnet
{
    /// <summary>Адреса домашних и рабочих сетей. Наружу визитка не уходит.</summary>
    public static bool IsPrivate(IPAddress ip) => ip.GetAddressBytes() is [var a, var b, _, _] && (a is 10 or 127 || a == 192 && b == 168 || a == 172 && b is >= 16 and < 32 || a == 169 && b == 254);

    public static IPAddress Broadcast(IPAddress ip, IPAddress mask) => new(ip.GetAddressBytes().Zip(mask.GetAddressBytes(), (a, m) => (byte)(a | ~m)).ToArray());

    /// <summary>Остальные адреса маленькой сети; у сетей больше 254 компьютеров — пусто.</summary>
    public static IEnumerable<IPAddress> Neighbours(IPAddress ip, IPAddress mask)
    {
        byte[] a = ip.GetAddressBytes(), m = mask.GetAddressBytes();
        if (m is not [255, 255, 255, var last] || last == 255) yield break;
        int first = a[3] & last, end = first | (byte)~last;
        for (int i = first + 1; i < end; i++) if (i != a[3]) yield return new IPAddress([a[0], a[1], a[2], (byte)i]);
    }
}

/// <summary>
/// Первое знакомство без кода. Стороны показывают одинаковые цифры, и человек их сверяет. Цифры зависят от сертификата соединения,
/// поэтому посредник получил бы на двух экранах разные. Подключающийся заранее присылает хеш своего числа:
/// подобрать число под нужные цифры, увидев чужое, нельзя.
/// </summary>
public static class Pairing
{
    public static byte[] Commit(ReadOnlySpan<byte> nonce) => SHA256.HashData(nonce);

    public static bool Matches(ReadOnlySpan<byte> commit, ReadOnlySpan<byte> nonce) => CryptographicOperations.FixedTimeEquals(commit, SHA256.HashData(nonce));

    public static string Digits(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> hostNonce, ReadOnlySpan<byte> certificateHash)
    {
        byte[] hash = HMACSHA256.HashData([.. clientNonce, .. hostNonce], [.. "BeastSpace pair"u8, .. certificateHash]);
        uint n = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return $"{n / 1000:000} {n % 1000:000}";
    }
}
