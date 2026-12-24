using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeastSpace.Core;

public enum ScreenSource { Virtual, Physical, Window }
public enum StereoMode { Auto, Mono, SideBySide }

/// <summary>Один экран в пространстве: источник, видеорежим и положение относительно глаз.</summary>
public sealed class ScreenConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Монитор";
    public bool Enabled { get; set; } = true;
    public ScreenSource Source { get; set; } = ScreenSource.Virtual;
    /// <summary>Имя дисплея (\\.\DISPLAY1) или часть заголовка окна.</summary>
    public string SourceName { get; set; } = "";

    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Hz { get; set; } = 60;
    public int ScalePercent { get; set; } = 100;

    /// <summary>Градусы: курс (вправо +), высота (вверх +), наклоны самой панели.</summary>
    public double Yaw { get; set; }
    public double Pitch { get; set; }
    public double Roll { get; set; }
    public double TiltX { get; set; }
    public double TiltY { get; set; }
    public double Distance { get; set; } = 2.0;
    public double DiagonalInches { get; set; } = 60;
    /// <summary>0 — плоский, 100 — радиус равен расстоянию до глаз.</summary>
    public double Curvature { get; set; }
    public double Opacity { get; set; } = 100;
    public bool HeadLocked { get; set; }

    [JsonIgnore] public double Aspect => (double)Math.Max(1, Width) / Math.Max(1, Height);
    [JsonIgnore] public double WidthMeters => DiagonalInches * 0.0254 * Aspect / Math.Sqrt(Aspect * Aspect + 1);
    [JsonIgnore] public double HeightMeters => WidthMeters / Aspect;
    [JsonIgnore] public double AngularWidth => 2 * Math.Atan(WidthMeters / 2 / Math.Max(0.1, Distance)) * 180 / Math.PI;
    [JsonIgnore] public double AngularHeight => 2 * Math.Atan(HeightMeters / 2 / Math.Max(0.1, Distance)) * 180 / Math.PI;

    /// <summary>Подбирает диагональ так, чтобы экран занимал заданный угол по ширине.</summary>
    public void SetAngularWidth(double degrees)
    {
        double w = 2 * Distance * Math.Tan(degrees * Math.PI / 360);
        DiagonalInches = Math.Round(w * Math.Sqrt(Aspect * Aspect + 1) / Aspect / 0.0254, 1);
    }

    public ScreenConfig Clone(bool newId = false)
    {
        var c = (ScreenConfig)MemberwiseClone();
        if (newId) c.Id = Guid.NewGuid().ToString("N");
        return c;
    }
}

/// <summary>Рабочее пространство: набор экранов плюс параметры изображения и слежения.</summary>
public sealed class Workspace
{
    public string Name { get; set; } = "Основное";
    public List<ScreenConfig> Screens { get; set; } = [];

    public FollowMode Follow { get; set; } = FollowMode.Anchored;
    public double Smoothing { get; set; } = 30;
    public double PredictionMs { get; set; } = 20;
    public double FollowThreshold { get; set; } = 18;
    public double FollowSpeed { get; set; } = 3;
    public bool LockRoll { get; set; }
    public bool RecenterPitch { get; set; } = true;

    public StereoMode Stereo { get; set; } = StereoMode.Auto;
    public double IpdMm { get; set; } = 65;
    /// <summary>Поле зрения по диагонали панели 16:10; у Beast — 58°.</summary>
    public double FovDiagonal { get; set; } = 58;
    public double Zoom { get; set; } = 100;
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }

    public double Brightness { get; set; } = 100;
    public double Contrast { get; set; } = 100;
    public double Saturation { get; set; } = 100;
    public double Gamma { get; set; } = 100;
    public double Warmth { get; set; }
    public double Sharpness { get; set; } = 25;
    public double DimUnfocused { get; set; }
    public bool FocusBorder { get; set; }
    public bool VSync { get; set; } = true;

    public Workspace Clone() => JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(this, ConfigStore.Json), ConfigStore.Json)!;

    [JsonIgnore] public IEnumerable<ScreenConfig> VirtualScreens => Screens.Where(s => s.Enabled && s.Source == ScreenSource.Virtual);
}

public sealed class GlassesConfig
{
    public byte VideoMode { get; set; } = 0x36;
    public bool SetModeOnStart { get; set; } = true;
    public bool RestoreOnStop { get; set; } = true;
    public int ImuRateCode { get; set; } = 4;
    public float[] GyroBias { get; set; } = [0, 0, 0];
}

public sealed class HotkeyConfig
{
    public HotkeyAction Action { get; set; }
    public string Keys { get; set; } = "";
}

public enum HotkeyAction
{
    Recenter, ToggleOutput, CycleFollow, CursorToGaze, ZoomIn, ZoomOut,
    BrightnessUp, BrightnessDown, FilmDarker, FilmLighter, NextWorkspace, FocusScreenHere,
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public string ActiveWorkspace { get; set; } = "Основное";
    public List<Workspace> Workspaces { get; set; } = [];
    public GlassesConfig Glasses { get; set; } = new();
    public List<HotkeyConfig> Hotkeys { get; set; } = [];
    public BridgeConfig Bridge { get; set; } = new();
    public string OutputDisplay { get; set; } = "";
    public bool KeepVirtualMonitors { get; set; }
    public bool KeepCursorOffGlasses { get; set; } = true;
    public bool CursorFollowsGaze { get; set; }
    public bool ArrangeDesktop { get; set; } = true;
    public bool CompatibleCapture { get; set; }
    /// <summary>Искать новую версию при запуске.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Пользователь уже согласился, что отправленный журнал виден всем.</summary>
    public bool LogsArePublicAccepted { get; set; }
    /// <summary>Видеокарта для виртуальных мониторов; пусто — та, к которой подключены очки.</summary>
    public string VirtualGpu { get; set; } = "";

    [JsonIgnore]
    public Workspace Active => Workspaces.FirstOrDefault(w => w.Name == ActiveWorkspace) ?? Workspaces[0];

    public static AppConfig CreateDefault()
    {
        var c = new AppConfig();
        c.Workspaces.Add(new Workspace { Name = "Основное", Screens = Layouts.Build("three", 0) });
        c.Hotkeys = DefaultHotkeys();
        return c;
    }

    public static List<HotkeyConfig> DefaultHotkeys() =>
    [
        new() { Action = HotkeyAction.Recenter, Keys = "Ctrl+Alt+C" },
        new() { Action = HotkeyAction.ToggleOutput, Keys = "Ctrl+Alt+H" },
        new() { Action = HotkeyAction.CycleFollow, Keys = "Ctrl+Alt+F" },
        new() { Action = HotkeyAction.CursorToGaze, Keys = "Ctrl+Alt+G" },
        new() { Action = HotkeyAction.FocusScreenHere, Keys = "Ctrl+Alt+V" },
        new() { Action = HotkeyAction.ZoomIn, Keys = "Ctrl+Alt+PageUp" },
        new() { Action = HotkeyAction.ZoomOut, Keys = "Ctrl+Alt+PageDown" },
        new() { Action = HotkeyAction.BrightnessUp, Keys = "Ctrl+Alt+F6" },
        new() { Action = HotkeyAction.BrightnessDown, Keys = "Ctrl+Alt+F5" },
        new() { Action = HotkeyAction.FilmDarker, Keys = "Ctrl+Alt+F8" },
        new() { Action = HotkeyAction.FilmLighter, Keys = "Ctrl+Alt+F7" },
        new() { Action = HotkeyAction.NextWorkspace, Keys = "Ctrl+Alt+N" },
    ];

    /// <summary>Приводит значения из файла к допустимым, чтобы повреждённый профиль не ломал запуск.</summary>
    public void Normalize()
    {
        Workspaces ??= [];
        Workspaces.RemoveAll(w => w is null);
        if (Workspaces.Count == 0) Workspaces.Add(new Workspace { Screens = Layouts.Build("three", 0) });
        Glasses ??= new();
        if (Glasses.GyroBias is not { Length: 3 } || Glasses.GyroBias.Any(v => !float.IsFinite(v) || Math.Abs(v) > 0.2f)) Glasses.GyroBias = [0, 0, 0];
        Glasses.ImuRateCode = Math.Clamp(Glasses.ImuRateCode, 0, VitureProtocol.ImuRates.Length - 1);
        if (VitureProtocol.VideoModes.All(m => m.Code != Glasses.VideoMode)) Glasses.VideoMode = 0x36;
        Bridge ??= new();
        Bridge.Code ??= "";
        Bridge.BitrateMbps = Math.Clamp(Bridge.BitrateMbps, 20, 400);
        if (Bridge.Port is < 1024 or > 65535) Bridge.Port = BridgeConfig.DefaultPort;
        if (!BridgeCode.IsSecret(Bridge.ShareSecret ?? "")) Bridge.ShareSecret = "";
        Hotkeys ??= [];
        foreach (var d in DefaultHotkeys())
            if (Hotkeys.All(h => h.Action != d.Action)) Hotkeys.Add(d);
        var names = new HashSet<string>();
        foreach (var w in Workspaces)
        {
            if (string.IsNullOrWhiteSpace(w.Name)) w.Name = "Без имени";
            string baseName = w.Name;
            for (int i = 2; !names.Add(w.Name); i++) w.Name = $"{baseName} {i}";
            w.Screens ??= [];
            w.Screens.RemoveAll(s => s is null);
            w.FovDiagonal = Clamp(w.FovDiagonal, 20, 120, 58);
            w.IpdMm = Clamp(w.IpdMm, 50, 80, 65);
            w.Zoom = Clamp(w.Zoom, 25, 400, 100);
            w.PredictionMs = Clamp(w.PredictionMs, 0, 60, 20);
            w.Smoothing = Clamp(w.Smoothing, 0, 100, 30);
            foreach (var s in w.Screens)
            {
                s.Width = Math.Clamp(s.Width, 640, 7680) & ~1;
                s.Height = Math.Clamp(s.Height, 480, 7680) & ~1;
                s.Hz = Math.Clamp(s.Hz, 24, 500);
                s.ScalePercent = Math.Clamp(s.ScalePercent, 100, 500);
                s.Distance = Clamp(s.Distance, 0.3, 20, 2);
                s.DiagonalInches = Clamp(s.DiagonalInches, 5, 600, 60);
                s.Curvature = Clamp(s.Curvature, 0, 100, 0);
                s.Opacity = Clamp(s.Opacity, 5, 100, 100);
                s.Yaw = Clamp(s.Yaw, -180, 180, 0);
                s.Pitch = Clamp(s.Pitch, -85, 85, 0);
                s.Roll = Clamp(s.Roll, -180, 180, 0);
                s.TiltX = Clamp(s.TiltX, -80, 80, 0);
                s.TiltY = Clamp(s.TiltY, -80, 80, 0);
            }
        }
        if (Workspaces.All(w => w.Name != ActiveWorkspace)) ActiveWorkspace = Workspaces[0].Name;
    }

    private static double Clamp(double v, double min, double max, double fallback) => double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
}

public static class ConfigStore
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path)) return AppConfig.CreateDefault();
        AppConfig config;
        try
        {
            config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json) ?? AppConfig.CreateDefault();
        }
        catch (JsonException)
        {
            File.Copy(path, path + ".broken", true);
            config = AppConfig.CreateDefault();
        }
        config.Normalize();
        return config;
    }

    public static void Save(string path, AppConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, Json));
        File.Move(temp, path, true);
    }
}
