using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Bridge;

/// <summary>Принятое сообщение. Буфер взят из пула: после разбора его надо вернуть через Dispose.</summary>
public readonly record struct BridgePacket(BridgeMessage Type, byte[] Buffer, int Length) : IDisposable
{
    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);
    public T Read<T>() where T : unmanaged => MemoryMarshal.Read<T>(Data);
    public void Dispose() => ArrayPool<byte>.Shared.Return(Buffer);
}

/// <summary>Шифрованное соединение двух копий программы. Писать можно из любых потоков, читать — из одного.</summary>
public sealed class BridgeConnection : IDisposable
{
    private const int MaxMessage = 16 << 20;
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly Lock _write = new();
    private readonly byte[] _head = new byte[5];
    private byte[] _out = new byte[1 << 18];

    private BridgeConnection(TcpClient tcp, SslStream ssl) { _tcp = tcp; _ssl = ssl; }

    public string Remote { get; private init; } = "";

    /// <summary>Подключается к хозяину и проверяет, что он знает тот же секрет.</summary>
    public static async Task<(BridgeConnection Link, BridgeWelcome Host)> ConnectAsync(IReadOnlyList<string> addresses, int port, string secret, BridgeHello me, CancellationToken cancel)
    {
        var door = await BridgeDoor.OpenAsync(addresses, port, cancel);
        try
        {
            await door.SendAsync(BridgeCode.Proof(secret, "client", door.CertificateHash), me, cancel);
            byte[] proof;
            BridgeWelcome welcome;
            try { (proof, welcome) = await door.ReceiveAsync<BridgeWelcome>(cancel); }
            catch (EndOfStreamException) { throw new IOException("Тот компьютер закрыл соединение. Проверьте, что BeastSpace обновлён на обоих."); }
            if (welcome.Answer != BridgeAnswer.Ok) throw new BridgeRefusedException(welcome.Answer);
            if (!CryptographicOperations.FixedTimeEquals(proof, BridgeCode.Proof(secret, "host", door.CertificateHash))) throw new AuthenticationException("Компьютер с очками не подтвердил, что это он.");
            return (door.ToConnection(), welcome);
        }
        catch { door.Dispose(); throw; }
    }

    /// <summary>Знакомится с хозяином: человек за тем компьютером сверяет цифры и разрешает. Возвращает общий с ним секрет.</summary>
    /// <param name="digits">Вызывается, когда цифры готовы и пора показать их здесь.</param>
    public static async Task<BridgePeer> PairAsync(IReadOnlyList<string> addresses, int port, BridgeHello me, Action<string> digits, CancellationToken cancel)
    {
        using var door = await BridgeDoor.OpenAsync(addresses, port, cancel);
        byte[] nonce = RandomNumberGenerator.GetBytes(BridgeDoor.BlockSize);
        await door.SendAsync(Pairing.Commit(nonce), me with { Request = BridgeRequest.Pair }, cancel);
        var (hostNonce, asking) = await door.ReceiveAsync<BridgeWelcome>(cancel);
        if (asking.Answer != BridgeAnswer.Asking) throw new BridgeRefusedException(asking.Answer);
        await door.SendAsync(nonce, me, cancel);
        digits(Pairing.Digits(nonce, hostNonce, door.CertificateHash));
        BridgeWelcome answer;
        try { (_, answer) = await door.ReceiveAsync<BridgeWelcome>(cancel); }
        catch (IOException) { throw new BridgeRefusedException(BridgeAnswer.Declined); }
        if (answer.Answer != BridgeAnswer.Ok || !BridgeCode.IsSecret(answer.Secret) || !BridgeBeacon.IsId(answer.Id)) throw new BridgeRefusedException(BridgeAnswer.Declined);
        return new BridgePeer { Id = answer.Id, Name = BridgeBeacon.CleanName(answer.Name), Address = door.Address, Port = port, Secret = answer.Secret };
    }

    internal static BridgeConnection Ready(TcpClient tcp, SslStream ssl)
    {
        tcp.NoDelay = true;
        tcp.SendTimeout = 3000;
        // Обе стороны шлют что-нибудь каждую секунду: тишина означает обрыв.
        tcp.ReceiveTimeout = 5000;
        return new BridgeConnection(tcp, ssl) { Remote = tcp.Client.RemoteEndPoint is IPEndPoint e ? new IPEndPoint(e.Address.IsIPv4MappedToIPv6 ? e.Address.MapToIPv4() : e.Address, e.Port).ToString() : "" };
    }

    public void Send<T>(BridgeMessage type, in T value) where T : unmanaged => Send(type, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));

    public void Send(BridgeMessage type, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second = default)
    {
        int length = first.Length + second.Length;
        lock (_write)
        {
            if (_out.Length < length + 5) _out = new byte[(length + 5) * 3 / 2];
            BinaryPrimitives.WriteInt32LittleEndian(_out, length);
            _out[4] = (byte)type;
            first.CopyTo(_out.AsSpan(5));
            second.CopyTo(_out.AsSpan(5 + first.Length));
            _ssl.Write(_out, 0, length + 5);
        }
    }

    public BridgePacket Receive()
    {
        _ssl.ReadExactly(_head);
        int length = BinaryPrimitives.ReadInt32LittleEndian(_head);
        if (length is < 0 or > MaxMessage) throw new IOException("Повреждённое сообщение моста.");
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try { _ssl.ReadExactly(buffer, 0, length); }
        catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
        return new BridgePacket((BridgeMessage)_head[4], buffer, length);
    }

    /// <summary>Обрывает и чтение, и запись, где бы они ни ждали.</summary>
    public void Dispose()
    {
        _tcp.Dispose();
        _ssl.Dispose();
    }

    /// <summary>Ошибки, которые означают обрыв связи, а не ошибку в программе.</summary>
    public static bool IsLinkError(Exception e) => e is IOException or SocketException or ObjectDisposedException or AuthenticationException or OperationCanceledException or InvalidOperationException;
}

/// <summary>До компьютера не достучаться: выключен, скрыт или закрыт брандмауэром.</summary>
public sealed class BridgeUnreachableException(string message, Exception inner) : IOException(message, inner);

/// <summary>Тот компьютер ответил, но не пустил.</summary>
public sealed class BridgeRefusedException(BridgeAnswer answer) : IOException(answer switch
{
    BridgeAnswer.Unknown => "Тот компьютер больше не помнит этот. Нажмите «Подключиться» в списке и разрешите подключение там ещё раз.",
    BridgeAnswer.Busy => "Очки там заняты. Чтобы забрать их, нажмите «Подключиться» в списке.",
    _ => "На том компьютере не разрешили подключение.",
})
{
    public BridgeAnswer Answer => answer;
}

/// <summary>
/// Соединение до проверки прав. Сертификат у хозяина свой, без центра сертификации, поэтому само шифрование ещё ничего не доказывает:
/// подлинность подтверждает секрет, привязанный к отпечатку сертификата, или сверка цифр человеком.
/// </summary>
public sealed class BridgeDoor : IDisposable
{
    public const int BlockSize = 32;
    private const int MaxText = 2048;
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private bool _taken;

    public byte[] CertificateHash { get; }
    public string Address { get; }

    private BridgeDoor(TcpClient tcp, SslStream ssl, byte[] hash, string address) => (_tcp, _ssl, CertificateHash, Address) = (tcp, ssl, hash, address);

    /// <summary>Пробует адреса по очереди: у компьютера может быть и провод, и Wi-Fi.</summary>
    public static async Task<BridgeDoor> OpenAsync(IReadOnlyList<string> addresses, int port, CancellationToken cancel)
    {
        Exception? error = null;
        foreach (string address in addresses)
        {
            var tcp = new TcpClient();
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(3000);
                await tcp.ConnectAsync(address, port, limit.Token);
                byte[] hash = [];
                var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) => { hash = c is null ? [] : SHA256.HashData(c.GetRawCertData()); return hash.Length > 0; });
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "BeastSpace", EnabledSslProtocols = SslProtocols.None }, limit.Token);
                return new BridgeDoor(tcp, ssl, hash, address);
            }
            catch (Exception e)
            {
                tcp.Dispose();
                if (!BridgeConnection.IsLinkError(e) || cancel.IsCancellationRequested) throw;
                // Отказ точнее, чем молчание: он говорит, что компьютер на месте.
                if (error is not SocketException { SocketErrorCode: SocketError.ConnectionRefused }) error = e;
            }
        }
        throw error ?? new IOException("Адрес компьютера неизвестен.");
    }

    public static async Task<BridgeDoor> AcceptAsync(TcpClient tcp, X509Certificate2 certificate, CancellationToken cancel)
    {
        try
        {
            var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.None }, cancel);
            return new BridgeDoor(tcp, ssl, SHA256.HashData(certificate.RawData), (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "");
        }
        catch { tcp.Dispose(); throw; }
    }

    /// <summary>Версия, 32 байта доказательства и описание. Первые 33 байта общие для всех версий: по ним старая программа поймёт, что пора обновиться.</summary>
    public async Task SendAsync<T>(byte[] block, T text, CancellationToken cancel)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(text), data = new byte[1 + BlockSize + 4 + json.Length];
        data[0] = BridgeConfig.Protocol;
        block.CopyTo(data, 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1 + BlockSize), json.Length);
        json.CopyTo(data, 5 + BlockSize);
        await _ssl.WriteAsync(data, cancel);
    }

    public async Task<(byte[] Block, T Text)> ReceiveAsync<T>(CancellationToken cancel) where T : class
    {
        var head = new byte[1 + BlockSize];
        await _ssl.ReadExactlyAsync(head, cancel);
        if (head[0] != BridgeConfig.Protocol)
        {
            try { await _ssl.WriteAsync(new byte[] { BridgeConfig.Protocol }.Concat(new byte[BlockSize]).ToArray(), cancel); } catch (IOException) { }
            throw new AuthenticationException("На компьютерах разные версии BeastSpace. Обновите программу на обоих.");
        }
        var size = new byte[4];
        await _ssl.ReadExactlyAsync(size, cancel);
        int length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is <= 0 or > MaxText) throw new IOException("Повреждённое приветствие моста.");
        var json = new byte[length];
        await _ssl.ReadExactlyAsync(json, cancel);
        try { return (head[1..], JsonSerializer.Deserialize<T>(json) ?? throw new IOException("Пустое приветствие моста.")); }
        catch (JsonException) { throw new IOException("Повреждённое приветствие моста."); }
    }

    /// <summary>Завершается, когда та сторона ушла или ожидание отменили.</summary>
    public async Task WaitForCloseAsync(CancellationToken cancel)
    {
        // Говорить той стороне сейчас нечего: и конец потока, и лишние данные означают, что ждать больше незачем.
        try { int read = await _ssl.ReadAsync(new byte[1], cancel); if (read > 0) Log.Warn("Мост: неожиданные данные при знакомстве."); }
        catch (Exception e) when (BridgeConnection.IsLinkError(e)) { }
    }

    public BridgeConnection ToConnection() { _taken = true; return BridgeConnection.Ready(_tcp, _ssl); }

    public void Dispose()
    {
        if (_taken) return;
        _ssl.Dispose();
        _tcp.Dispose();
    }
}
