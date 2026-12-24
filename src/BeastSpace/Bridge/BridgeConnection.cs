using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BeastSpace.Core;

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
    private const byte Version = 1;
    private const int MaxMessage = 16 << 20;
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly Lock _write = new();
    private readonly byte[] _head = new byte[5];
    private byte[] _out = new byte[1 << 18];

    private BridgeConnection(TcpClient tcp, SslStream ssl) { _tcp = tcp; _ssl = ssl; }

    public string Remote { get; private init; } = "";

    /// <summary>Подключается к хозяину и проверяет, что он знает тот же секрет.</summary>
    public static async Task<BridgeConnection> ConnectAsync(BridgeCode code, CancellationToken cancel)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(code.Host, code.Port, cancel);
            byte[] hash = [];
            // Сертификат у хозяина свой, без центра сертификации: подлинность доказывает секрет, привязанный к его отпечатку.
            var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) => { hash = c is null ? [] : SHA256.HashData(c.GetRawCertData()); return hash.Length > 0; });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "BeastSpace", EnabledSslProtocols = SslProtocols.None }, cancel);
            var hello = new byte[33];
            hello[0] = Version;
            BridgeCode.Proof(code.Secret, "client", hash).CopyTo(hello, 1);
            await ssl.WriteAsync(hello, cancel);
            var reply = new byte[33];
            try { await ssl.ReadExactlyAsync(reply, cancel); }
            catch (IOException) { throw new AuthenticationException("Код моста не подошёл. Скопируйте его заново на компьютере с очками."); }
            if (reply[0] != Version) throw new AuthenticationException("На компьютерах разные версии BeastSpace.");
            if (!CryptographicOperations.FixedTimeEquals(reply.AsSpan(1), BridgeCode.Proof(code.Secret, "host", hash))) throw new AuthenticationException("Компьютер с очками не подтвердил код моста.");
            return Ready(tcp, ssl);
        }
        catch { tcp.Dispose(); throw; }
    }

    /// <summary>Сторона хозяина: null, если подключившийся не знает секрета.</summary>
    public static async Task<BridgeConnection?> AcceptAsync(TcpClient tcp, X509Certificate2 certificate, string secret, CancellationToken cancel)
    {
        try
        {
            var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.None }, cancel);
            byte[] hash = SHA256.HashData(certificate.RawData);
            var hello = new byte[33];
            await ssl.ReadExactlyAsync(hello, cancel);
            bool known = CryptographicOperations.FixedTimeEquals(hello.AsSpan(1), BridgeCode.Proof(secret, "client", hash));
            if (!known) { tcp.Dispose(); return null; }
            var reply = new byte[33];
            reply[0] = Version;
            BridgeCode.Proof(secret, "host", hash).CopyTo(reply, 1);
            await ssl.WriteAsync(reply, cancel);
            if (hello[0] != Version) { tcp.Dispose(); return null; }
            return Ready(tcp, ssl);
        }
        catch { tcp.Dispose(); throw; }
    }

    private static BridgeConnection Ready(TcpClient tcp, SslStream ssl)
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
