using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BeastSpace.Core;

/// <summary>Мост: очки подключены к одному компьютеру (хозяин), картинку рисует другой.</summary>
public sealed class BridgeConfig
{
    public const int DefaultPort = 47800;
    /// <summary>Очки берём у другого компьютера.</summary>
    public bool UseRemote { get; set; }
    public string Code { get; set; } = "";
    public int BitrateMbps { get; set; } = 120;
    /// <summary>Отдаём свои очки другому компьютеру.</summary>
    public bool Share { get; set; }
    public string ShareSecret { get; set; } = "";
    public int Port { get; set; } = DefaultPort;
}

public enum BridgeMessage : byte { Hello = 1, State, Pose, HidRequest, HidReply, HidReport, VideoStart, VideoFrame, VideoAck, VideoStop, Hidden, Ping }

/// <summary>Состояние хозяина очков. ProductId 0 — очки не подключены, Width 0 — их дисплея нет.</summary>
public sealed record BridgeState(int ProductId, double ImuRate, bool ImuRunning, float Temperature, bool BiasReady, float[] Bias, int Width, int Height, int Hz, int Generation, double Fps, string Error);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct BridgePose
{
    public Quaternion Orientation;
    public Vector3 AngularVelocity;
    public float AgeSeconds;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct BridgeVideo { public int Width, Height, Hz; }

[Flags]
public enum FrameFlags { None = 0, LockRoll = 1, HeadLocked = 2, Stereo = 4 }

/// <summary>С какой позой и проекцией нарисован кадр: по этим данным хозяин доворачивает его под текущую позу.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct FrameMeta
{
    public int Tag;
    public FrameFlags Flags;
    public Quaternion Head, Reference;
    public float Smoothing, PredictionSeconds;
    /// <summary>Тангенсы половин поля зрения очков, сдвиг оптической оси и запас кадра по краям.</summary>
    public float TanX, TanY, OffsetX, OffsetY, MarginX, MarginY;
}

/// <summary>Адрес хозяина и 80-битный секрет одной строкой: 192.168.1.20/ABCD-EFGH-JKMN-PQRS.</summary>
public sealed record BridgeCode(string Host, int Port, string Secret)
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int SecretLength = 16;

    public static string NewSecret() => RandomNumberGenerator.GetString(Alphabet, SecretLength);

    public static bool IsSecret(string s) => s.Length == SecretLength && s.All(Alphabet.Contains);

    public static BridgeCode? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        int slash = text.LastIndexOf('/');
        if (slash <= 0) return null;
        string host = text[..slash].Trim();
        int port = BridgeConfig.DefaultPort;
        if (host.LastIndexOf(':') is var colon and > 0)
        {
            if (!int.TryParse(host.AsSpan(colon + 1), out port) || port is < 1 or > 65535) return null;
            host = host[..colon];
        }
        if (!(IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && host.Count(c => c == '.') == 3) && Uri.CheckHostName(host) != UriHostNameType.Dns) return null;
        // O, I и L в секрете не бывает: это опечатки вместо 0 и 1.
        string secret = string.Concat(text[(slash + 1)..].ToUpperInvariant().Where(c => c != '-' && !char.IsWhiteSpace(c))).Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return IsSecret(secret) ? new BridgeCode(host, port, secret) : null;
    }

    public override string ToString() => $"{Host}{(Port == BridgeConfig.DefaultPort ? "" : $":{Port}")}/{string.Join('-', Secret.Chunk(4).Select(c => new string(c)))}";

    /// <summary>
    /// Доказательство знания секрета, привязанное к сертификату соединения: посредник со своим сертификатом получит бесполезное значение.
    /// </summary>
    public static byte[] Proof(string secret, string role, ReadOnlySpan<byte> certificateHash)
    {
        byte[] name = Encoding.ASCII.GetBytes(role);
        var data = new byte[name.Length + certificateHash.Length];
        name.CopyTo(data, 0);
        certificateHash.CopyTo(data.AsSpan(name.Length));
        return HMACSHA256.HashData(Encoding.ASCII.GetBytes(secret), data);
    }
}

/// <summary>Доворот готового кадра под новую позу головы. Для чистого вращения он геометрически точен.</summary>
public static class Reprojection
{
    /// <summary>Размер кадра с запасом по краям: на него хватает поворота, пока кадр в пути.</summary>
    public static (int Width, int Height) FrameSize(int width, int height, bool stereo)
    {
        const double margin = 1.15;
        // 4096 — предел ширины H.264; кратность 16 избавляет от обрезки в кодеке.
        int w = Math.Min(4096, (int)(width * margin)) / 16 * 16, h = Math.Min(2304, (int)(height * margin)) / 16 * 16;
        if (stereo) w = w / 32 * 32;
        return (w, h);
    }

    /// <summary>Поза камеры на хозяине, посчитанная так же, как её считает рисующий компьютер.</summary>
    public static Quaternion Head(in FrameMeta f, Quaternion raw)
    {
        if (f.Flags.HasFlag(FrameFlags.HeadLocked)) return f.Head;
        var view = Quaternion.Normalize(Quaternion.Conjugate(f.Reference) * raw);
        if (!f.Flags.HasFlag(FrameFlags.LockRoll)) return view;
        var (yaw, pitch) = ViewController.YawPitch(view);
        return Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0);
    }

    /// <summary>Поворот луча из новой камеры в камеру, которой нарисован кадр.</summary>
    public static Quaternion Delta(in FrameMeta f, Quaternion head) => Quaternion.Normalize(Quaternion.Conjugate(f.Head) * head);

    /// <summary>Точка кадра (−1..1), которую надо показать в точке ndc дисплея. То же считает шейдер reproject.hlsl.</summary>
    public static Vector2? Source(in FrameMeta f, Quaternion delta, Vector2 ndc)
    {
        var ray = Vector3.Transform(new Vector3(ndc.X * f.TanX - f.OffsetX, ndc.Y * f.TanY - f.OffsetY, -1), delta);
        if (ray.Z >= -1e-4f) return null;
        return new Vector2((ray.X / -ray.Z + f.OffsetX) / (f.TanX * f.MarginX), (ray.Y / -ray.Z + f.OffsetY) / (f.TanY * f.MarginY));
    }
}
