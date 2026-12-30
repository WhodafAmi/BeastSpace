using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BeastSpace.Core;

/// <summary>Компьютер, с которым уже знакомы, и общий с ним секрет.</summary>
public sealed class BridgePeer
{
    /// <summary>Пусто, пока известны только адрес и код: узнаётся при первом подключении.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Последний адрес. Если компьютер виден в сети, берётся свежий.</summary>
    public string Address { get; set; } = "";
    public int Port { get; set; } = BridgeConfig.DefaultPort;
    public string Secret { get; set; } = "";
    /// <summary>Тот компьютер не принимает входящих: просим его подключиться самому, не тратя время на попытки.</summary>
    public bool CallsBack { get; set; }
}

/// <summary>Мост: очки подключены к одному компьютеру (хозяин), картинку рисует другой.</summary>
public sealed class BridgeConfig
{
    public const int DefaultPort = 47800, Protocol = 2;
    private const int MaxPeers = 32;
    /// <summary>Постоянный номер этой копии программы: адрес и имя компьютера могут смениться.</summary>
    public string Id { get; set; } = "";
    /// <summary>Имя в списках других компьютеров; пусто — имя компьютера.</summary>
    public string Name { get; set; } = "";
    /// <summary>Другие компьютеры видят этот и могут попросить его очки.</summary>
    public bool Visible { get; set; } = true;
    /// <summary>Очки берём у другого компьютера — первого из Known.</summary>
    public bool UseRemote { get; set; }
    /// <summary>Чьи очки можно брать. Первый — выбранный.</summary>
    public List<BridgePeer> Known { get; set; } = [];
    /// <summary>Кому разрешено брать наши очки.</summary>
    public List<BridgePeer> Trusted { get; set; } = [];
    public int BitrateMbps { get; set; } = 120;
    /// <summary>Во сколько раз кадр для моста плотнее дисплея очков: запас нужен, чтобы доворот не съедал чёткость букв.</summary>
    public double Detail { get; set; } = Reprojection.FineDetail;
    /// <summary>Секрет для подключения по коду вручную.</summary>
    public string ShareSecret { get; set; } = "";
    public int Port { get; set; } = DefaultPort;
    /// <summary>Код из версий до 0.5; переносится в Known.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public BridgePeer? Current => Known.Count > 0 ? Known[0] : null;

    /// <summary>Делает компьютер выбранным. Список заменяется целиком: его читают и другие потоки.</summary>
    public void Select(BridgePeer peer) => Known = [peer, .. Known.Where(p => !ReferenceEquals(p, peer) && !(peer.Id.Length > 0 && p.Id == peer.Id) && !(p.Id.Length == 0 && p.Address == peer.Address)).Take(MaxPeers - 1)];

    public void Trust(BridgePeer peer) => Trusted = [peer, .. Trusted.Where(p => p.Id != peer.Id).Take(MaxPeers - 1)];

    public void Normalize()
    {
        if (!BridgeBeacon.IsId(Id)) Id = BridgeBeacon.NewId();
        Name = BridgeBeacon.CleanName(Name);
        BitrateMbps = Math.Clamp(BitrateMbps, 8, 400);
        Detail = Detail > 1 ? Reprojection.FineDetail : 1;
        if (Port is < 1024 or > 65535) Port = DefaultPort;
        if (!BridgeCode.IsSecret(ShareSecret ?? "")) ShareSecret = "";
        Known = Valid(Known, p => p.Id.Length == 0 || BridgeBeacon.IsId(p.Id));
        Trusted = Valid(Trusted, p => BridgeBeacon.IsId(p.Id));
        if (BridgeCode.Parse(Code) is { } old && Known.Count == 0) Known = [old.ToPeer()];
        Code = null;
        if (Known.Count == 0) UseRemote = false;

        static List<BridgePeer> Valid(List<BridgePeer>? list, Func<BridgePeer, bool> ok)
        {
            var result = (list ?? []).Where(p => p is { Id: not null, Address: not null } && BridgeCode.IsSecret(p.Secret ?? "") && p.Port is > 0 and < 65536 && ok(p)).Take(MaxPeers).ToList();
            foreach (var p in result) p.Name = BridgeBeacon.CleanName(p.Name);
            return result;
        }
    }
}

public enum BridgeRequest
{
    /// <summary>Связь восстанавливается сама: занятые очки не отбираем.</summary>
    Connect,
    /// <summary>Пользователь выбрал компьютер: очки нужны здесь.</summary>
    Take,
    /// <summary>Знакомство: спросить человека за тем компьютером.</summary>
    Pair,
    /// <summary>Подключился компьютер с очками: он отдаёт их сам. Так мост работает, даже если входящие к нему закрыты.</summary>
    Offer,
    /// <summary>Знакомство по инициативе компьютера с очками или в ответ на просьбу к нему.</summary>
    PairOffer,
}

/// <param name="Insist">Очки отдаёт человек кнопкой, а не программа в ответ на просьбу.</param>
public sealed record BridgeHello(BridgeRequest Request, string Id, string Name, bool Insist = false);

/// <summary>Asking — спрашиваем человека здесь, Confirm — спросите человека у себя.</summary>
public enum BridgeAnswer { Ok, Unknown, Busy, Asking, Declined, Confirm }

/// <param name="Take">Очки нужны, даже если на том компьютере ими сейчас пользуются.</param>
public sealed record BridgeWelcome(BridgeAnswer Answer, string Id, string Name, string Secret = "", bool Take = false);

public enum BridgeMessage : byte { Hello = 1, State, Pose, HidRequest, HidReply, HidReport, VideoStart, VideoFrame, VideoAck, VideoStop, Hidden, Ping, AudioFrame, AudioStop, TraceRequest, TraceResult, Input, Command, Remote, PhoneLog, Layout }

/// <summary>Состояние хозяина очков. ProductId 0 — очки не подключены, Width 0 — их дисплея нет.</summary>
/// <param name="Stalls">Сколько раз с начала показа кадр в очках опоздал.</param>
/// <param name="Audio">Устройство, где сейчас звучит присланный звук; пусто — не звучит.</param>
/// <param name="Adjust">Поправки датчика: масштаб поворота, наклон. null — та версия их ещё не знает.</param>
public sealed record BridgeState(int ProductId, double ImuRate, bool ImuRunning, float Temperature, bool BiasReady, float[] Bias, int Width, int Height, int Hz, int Generation, double Fps, string Error,
    long Stalls = 0, string Audio = "", float[]? Adjust = null, bool Atlas = false, bool Native = false);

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
public enum FrameFlags { None = 0, LockRoll = 1, HeadLocked = 2, Stereo = 4, Atlas = 8 }

/// <summary>Экран в общем кадре: где он стоит в пространстве и какой участок кадра занимает (масштаб и начало, доли).</summary>
public sealed record AtlasScreen(ScreenConfig Screen, float ScaleX, float ScaleY, float X, float Y);

/// <summary>Расстановка для показа на хозяине: действует с кадра FromTag.</summary>
public sealed record AtlasLayout(int FromTag, SpaceSurface Surface, double IpdMm, bool NeckModel, bool SwapEyes, SpaceBackground Background, double BackgroundBrightness, AtlasScreen[] Screens, bool Flat = false);

/// <summary>
/// Общий кадр: экраны плоскими картинками рядом друг с другом. Расставляет их в пространстве сам хозяин очков по своему датчику,
/// поэтому поворот головы не ждёт ни сети, ни кодека.
/// </summary>
public static class Atlas
{
    /// <summary>Самый большой кадр H.264 уровня 5.2 при 60 Гц.</summary>
    public const int Width = 4096, Height = 2160;

    /// <summary>Сетка, в которой самый мелкий экран остаётся как можно крупнее.</summary>
    public static (int X, int Y, int Width, int Height)[] Place(IReadOnlyList<(int Width, int Height)> sources)
    {
        int n = sources.Count, best = 1;
        double Scale(int i, int columns) => Math.Min(1, Math.Min(Width / columns / (double)Math.Max(1, sources[i].Width), Height / ((n + columns - 1) / columns) / (double)Math.Max(1, sources[i].Height)));
        double Worst(int columns) => Enumerable.Range(0, n).Min(i => Scale(i, columns));
        for (int columns = 2; columns <= n; columns++) if (Worst(columns) > Worst(best)) best = columns;
        int rows = (n + best - 1) / Math.Max(1, best);
        return [.. sources.Select((s, i) => (i % best * (Width / best), i / best * (Height / rows), Math.Max(2, (int)(s.Width * Scale(i, best)) & ~1), Math.Max(2, (int)(s.Height * Scale(i, best)) & ~1)))];
    }
}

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
    public BridgePeer ToPeer() => new() { Address = Host, Port = Port, Secret = Secret };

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
    /// <summary>Для 1080p 2208×1232 превращается в 2752×1552.</summary>
    public const double FineDetail = 1.25;

    /// <summary>Плотность, при которой кадр ещё вмещается в H.264 уровня 5.2 — предел большинства видеокарт.</summary>
    public static double FitDetail(int width, int height, int hz, bool stereo, double wanted)
    {
        if (stereo) return 1;
        double fit = Math.Min(wanted, Math.Sqrt(2_073_600.0 * 256 / (width * 1.15 * height * 1.15 * hz)));
        return fit < 1.05 ? 1 : fit;
    }

    /// <summary>Размер кадра с запасом по краям: на него хватает поворота, пока кадр в пути.</summary>
    /// <param name="detail">Плотность кадра. Для стереопары не действует: она и так упирается в предел ширины.</param>
    public static (int Width, int Height) FrameSize(int width, int height, bool stereo, double detail = 1)
    {
        double margin = 1.15 * (stereo ? 1 : detail);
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
