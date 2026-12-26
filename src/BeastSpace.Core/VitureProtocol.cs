using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BeastSpace.Core;

/// <summary>Кадр протокола VITURE Gen2 (Beast): идентификатор сообщения и полезная нагрузка.</summary>
public readonly record struct VitureFrame(ushort MessageId, byte[] Payload)
{
    public bool IsReply => MessageId is >= 0x2000 and < 0x7000;
    /// <summary>Первый байт ответа: 0 — успех.</summary>
    public byte Status => Payload.Length > 0 ? Payload[0] : (byte)0xFF;
    public int Value => Payload.Length > 1 ? Payload[1] : 0;
}

/// <summary>Один отсчёт IMU уже в системе координат приложения: X вправо, Y вверх, Z назад.</summary>
/// <param name="Magnetic">Магнитометр в осях датчика; в слиянии не участвует, только наблюдаем.</param>
public readonly record struct ImuSample(long TimestampNs, Vector3 Gyro, Vector3 Accel, float TemperatureC, Vector3 Magnetic = default);

/// <summary>
/// Протокол HID очков VITURE Gen2. Отчёт 64 байта, little-endian:
/// 0 — 0x10, 1 — 0x00/флаг, 2 — id (u16), 4 — длина (u16), 6 — сумма байт нагрузки (u16), 8 — нагрузка.
/// </summary>
public static class VitureProtocol
{
    public const int VendorId = 0x35CA;
    public const int ReportSize = 64;
    public const int HeaderSize = 8;
    public const ushort ReplyOffset = 0x2000;

    public const ushort SetBrightness = 0x0122, GetBrightness = 0x3122;
    public const ushort SetVolume = 0x0201, GetVolume = 0x3201;
    public const ushort SetNativeMode = 0x0140, GetNativeMode = 0x3140;
    public const ushort SetNativeDisplayMode = 0x0142, GetNativeDisplayMode = 0x3142;
    public const ushort SetDof = 0x0143, GetDof = 0x3143;
    public const ushort SetSideMode = 0x0144, GetSideMode = 0x3144;
    public const ushort SetDistance = 0x0127, GetDistance = 0x3127;
    public const ushort SetSize = 0x0128, GetSize = 0x3128;
    public const ushort SetFilm = 0x0330, GetFilm = 0x3330;
    public const ushort SetDutyCycle = 0x0125, GetDutyCycle = 0x3125;
    public const ushort Recenter = 0x0130;
    public const ushort GetWear = 0x3321;
    public const ushort GetFirmware = 0x3003;
    public const ushort ImuControl = 0x0301;

    public const ushort ReportImuRaw = 0x7309, ReportImuRawAlt = 0x6309;
    public const ushort ReportBrightness = 0x7122, ReportVolume = 0x7201, ReportFilm = 0x7330;
    public const ushort ReportDof = 0x7143, ReportDisplayMode = 0x7142, ReportWear = 0x7321;
    /// <summary>Долгое нажатие R1; приходит без значения.</summary>
    public const ushort ReportRecenter = 0x7130;
    /// <summary>Не из протокола очков: громкость, нажатая на очках и пойманная в Windows. 1 — громче, 0 — тише.</summary>
    public const ushort SystemVolume = 0x7F01;

    public const int MaxBrightness = 8, MaxVolume = 15, MaxFilm = 8;

    /// <summary>Частоты IMU по коду. Код 5 (1000 Гц) прошивка Beast отклоняет.</summary>
    public static readonly int[] ImuRates = [60, 90, 120, 240, 500];

    /// <summary>Команды, которые программа отправляет сама. Чужие, например прошивочные, мост не пропускает.</summary>
    public static bool IsKnownRequest(ushort id) => id is
        SetBrightness or GetBrightness or SetVolume or GetVolume or SetNativeMode or GetNativeMode or SetNativeDisplayMode or GetNativeDisplayMode
        or SetDof or GetDof or SetSideMode or GetSideMode or SetDistance or GetDistance or SetSize or GetSize or SetFilm or GetFilm
        or SetDutyCycle or GetDutyCycle or Recenter or GetWear or GetFirmware or ImuControl;

    public static bool IsBeast(int productId) => productId is 0x1201 or 0x1211 or 0x1221;

    /// <summary>Режимы видео, которые Beast принимает в родном режиме.</summary>
    public static readonly IReadOnlyList<GlassesVideoMode> VideoModes =
    [
        new(0x36, "2D 1920×1200 · 120 Гц (рекомендуется)", 1920, 1200, 120, false),
        new(0x34, "2D 1920×1200 · 60 Гц", 1920, 1200, 60, false),
        new(0x33, "2D 1920×1080 · 120 Гц", 1920, 1080, 120, false),
        new(0x31, "2D 1920×1080 · 60 Гц", 1920, 1080, 60, false),
        new(0x3A, "3D стерео 3840×1200 · 60 Гц", 3840, 1200, 60, true),
        new(0x37, "3D стерео 3840×1080 · 60 Гц", 3840, 1080, 60, true),
        new(0x40, "UltraWide 3840×1200 · 60 Гц", 3840, 1200, 60, false),
        new(0x3D, "UltraWide 3840×1080 · 60 Гц", 3840, 1080, 60, false),
    ];

    /// <summary>
    /// Что пробовать, если очки не приняли режим. На проверенных Beast так вышло с 1920×1200@120:
    /// режим не меняется, а дисплей пропадает, пока не включить другой. Сначала те, что сохраняют частоту.
    /// </summary>
    public static IEnumerable<byte> VideoModeFallbacks(byte wanted)
    {
        byte[] flat = [0x33, 0x34, 0x31], stereo = [0x37, 0x3A];
        byte[] order = IsStereoMode(wanted) == true ? [.. stereo, .. flat] : flat;
        return order.Where(m => m != wanted);
    }

    /// <summary>true/false — известно по коду режима, null — код неизвестен.</summary>
    public static bool? IsStereoMode(int code) => code switch
    {
        >= 0x37 and <= 0x3C => true,
        >= 0x31 and <= 0x42 => false,
        _ => null,
    };

    public static byte[] Build(ushort messageId, params ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ReportSize - HeaderSize) throw new ArgumentException("Слишком длинная нагрузка", nameof(payload));
        var b = new byte[ReportSize];
        b[0] = 0x10;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), messageId);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), Sum(payload));
        payload.CopyTo(b.AsSpan(HeaderSize));
        return b;
    }

    public static bool TryParse(ReadOnlySpan<byte> report, out VitureFrame frame)
    {
        frame = default;
        if (report.Length < HeaderSize || report[0] < 0x10 || report[0] > 0xEF) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(report[4..]);
        if (length > report.Length - HeaderSize) return false;
        var payload = report.Slice(HeaderSize, length);
        if (BinaryPrimitives.ReadUInt16LittleEndian(report[6..]) != Sum(payload)) return false;
        frame = new VitureFrame(BinaryPrimitives.ReadUInt16LittleEndian(report[2..]), payload.ToArray());
        return true;
    }

    /// <summary>Разбирает сырой отсчёт IMU. Датчик Beast: x вправо, y вниз, z вперёд; гироскоп рад/с, акселерометр g.</summary>
    public static bool TryParseImu(in VitureFrame frame, out ImuSample sample)
    {
        sample = default;
        if (frame.MessageId is not (ReportImuRaw or ReportImuRawAlt) || frame.Payload.Length < 49) return false;
        ReadOnlySpan<byte> p = frame.Payload;
        long micros = BinaryPrimitives.ReadUInt32LittleEndian(p);
        long millis = BinaryPrimitives.ReadUInt32LittleEndian(p[4..]);
        long age = p[46] | p[47] << 8 | p[48] << 16;
        var gyro = ReadVector(p[10..]);
        var accel = ReadVector(p[22..]);
        if (!IsFinite(gyro) || !IsFinite(accel)) return false;
        sample = new ImuSample(
            millis * 1_000_000 + (micros - age) * 1000,
            new Vector3(gyro.X, -gyro.Y, -gyro.Z),
            new Vector3(accel.X, -accel.Y, -accel.Z),
            BinaryPrimitives.ReadUInt16LittleEndian(p[8..]) * 0.2f,
            ReadVector(p[34..]));
        return true;
    }

    public static string ReadText(in VitureFrame reply) =>
        reply.Payload.Length <= 1 ? "" : Encoding.ASCII.GetString(reply.Payload, 1, reply.Payload.Length - 1).Trim('\0', ' ', '?');

    private static Vector3 ReadVector(ReadOnlySpan<byte> p) => new(
        BinaryPrimitives.ReadSingleLittleEndian(p),
        BinaryPrimitives.ReadSingleLittleEndian(p[4..]),
        BinaryPrimitives.ReadSingleLittleEndian(p[8..]));

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static ushort Sum(ReadOnlySpan<byte> data)
    {
        ushort s = 0;
        foreach (byte b in data) s += b;
        return s;
    }
}

public sealed record GlassesVideoMode(byte Code, string Name, int Width, int Height, int Hz, bool Stereo)
{
    public override string ToString() => Name;
}
