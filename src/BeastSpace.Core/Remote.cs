using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Text;

namespace BeastSpace.Core;

/// <summary>Что телефон просит сделать с вводом компьютера.</summary>
public enum InputKind : byte
{
    /// <summary>Сдвиг мыши: A, B — пиксели.</summary>
    Move = 1,
    /// <summary>A — кнопка (0 левая, 1 правая, 2 средняя), B — 1 нажата, 0 отпущена.</summary>
    Button,
    /// <summary>A — по горизонтали, B — по вертикали, 120 = один щелчок колеса.</summary>
    Wheel,
    /// <summary>A — код клавиши Windows, B — 1 нажата, 0 отпущена.</summary>
    Key,
    /// <summary>Готовый текст: печатается как есть, независимо от раскладки.</summary>
    Text,
    /// <summary>Лазерная указка: A, B — курс и высота телефона в сотых долях градуса.</summary>
    Point,
    /// <summary>Телефон направлен туда, куда смотрят очки: совместить. A, B — как у Point.</summary>
    PointZero,
}

public readonly record struct RemoteInput(InputKind Kind, int A = 0, int B = 0, string Text = "")
{
    private const int Head = 9;
    public const int MaxText = 4000;

    public byte[] Pack()
    {
        var text = Encoding.UTF8.GetBytes(Text.Length > MaxText ? Text[..MaxText] : Text);
        var data = new byte[Head + text.Length];
        data[0] = (byte)Kind;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), A);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(5), B);
        text.CopyTo(data, Head);
        return data;
    }

    public static RemoteInput? Parse(ReadOnlySpan<byte> data) =>
        data.Length < Head || data.Length > Head + MaxText * 4 || !Enum.IsDefined((InputKind)data[0]) ? null
        : new((InputKind)data[0], BinaryPrimitives.ReadInt32LittleEndian(data[1..]), BinaryPrimitives.ReadInt32LittleEndian(data[5..]), Encoding.UTF8.GetString(data[Head..]));
}

/// <summary>Просьба телефона изменить настройки компьютера.</summary>
public sealed record RemoteCommand(string Op, string Id = "", string Value = "", double Number = 0);

public sealed record RemoteScreen(string Id, string Name, bool Virtual, bool Enabled, int Width, int Height, int Scale, double Yaw, double Pitch,
    double Distance, double Diagonal, double Curvature, bool HeadLocked);

/// <summary>Что сейчас на компьютере: по этому телефон рисует пульт.</summary>
/// <param name="Id">Постоянный номер компьютера и его адреса, включая VPN: телефон запоминает их для подключения из другой сети.</param>
public sealed record RemoteState(string Id, string Name, string[] Addresses, bool Showing, string Status, int Follow, double Smoothing, double PredictionMs,
    double IpdMm, double Fov, double LatencyMs, int Bitrate, bool Sound, RemoteScreen[] Screens);

/// <summary>Лазерная указка: куда направлен верхний край телефона.</summary>
public static class Pointing
{
    /// <summary>Из позы датчика Android (мир: x вправо, y вперёд, z вверх) — курс (вправо +) и высота в градусах.</summary>
    public static (double Yaw, double Pitch) Angles(Quaternion phone)
    {
        var d = Vector3.Transform(Vector3.UnitY, Quaternion.Normalize(phone));
        return (Math.Atan2(d.X, d.Y) * 180 / Math.PI, Math.Asin(Math.Clamp(d.Z, -1, 1)) * 180 / Math.PI);
    }

    /// <summary>Направление луча в пространстве экранов: тот же счёт, что у взгляда.</summary>
    public static Quaternion Ray(double yaw, double pitch) => Quaternion.CreateFromYawPitchRoll((float)(-yaw * Math.PI / 180), (float)(pitch * Math.PI / 180), 0);
}

/// <summary>Клавиши внешней клавиатуры Android → коды Windows. Раскладку выбирает Windows.</summary>
public static class KeyMap
{
    public static int Windows(int android) => android switch
    {
        >= 7 and <= 16 => '0' + android - 7,
        >= 29 and <= 54 => 'A' + android - 29,
        >= 131 and <= 142 => 0x70 + android - 131,
        >= 144 and <= 153 => 0x60 + android - 144,
        19 => 0x26, 20 => 0x28, 21 => 0x25, 22 => 0x27,
        55 => 0xBC, 56 => 0xBE, 57 => 0xA4, 58 => 0xA5, 59 => 0xA0, 60 => 0xA1, 61 => 0x09, 62 => 0x20,
        66 or 160 => 0x0D, 67 => 0x08, 68 => 0xC0, 69 => 0xBD, 70 => 0xBB, 71 => 0xDB, 72 => 0xDD, 73 => 0xDC, 74 => 0xBA, 75 => 0xDE, 76 => 0xBF,
        92 => 0x21, 93 => 0x22, 111 => 0x1B, 112 => 0x2E, 113 => 0xA2, 114 => 0xA3, 115 => 0x14, 116 => 0x91, 117 => 0x5B, 118 => 0x5C,
        120 => 0x2C, 121 => 0x13, 122 => 0x24, 123 => 0x23, 124 => 0x2D, 143 => 0x90,
        154 => 0x6F, 155 => 0x6A, 156 => 0x6D, 157 => 0x6B, 158 => 0x6E,
        _ => 0,
    };
}

/// <summary>Адреса, по которым этот компьютер можно найти, включая VPN.</summary>
public static class OwnAddresses
{
    /// <summary>Домашние сети и диапазон, из которого раздают адреса Tailscale.</summary>
    public static bool Reachable(IPAddress ip) => ip.GetAddressBytes() is [var a, var b, _, _] && (a == 10 || a == 192 && b == 168 || a == 172 && b is >= 16 and < 32 || a == 100 && b is >= 64 and < 128);

    public static string[] All() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && !n.Name.StartsWith("vEthernet", StringComparison.Ordinal))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && Reachable(a.Address))
        .Select(a => a.Address.ToString()).Distinct().Take(6).ToArray();
}
