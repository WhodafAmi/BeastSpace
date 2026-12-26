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
    /// <summary>Имя дисплея (\\.\DISPLAY1) или часть заголовка окна. Для экрана ПК пусто — основной.</summary>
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
    /// <summary>3D-картинка на экране: каждому глазу достаётся своя половина.</summary>
    public ScreenContent Content { get; set; }
    public bool SwapEyes { get; set; }

    /// <summary>Ширина того, что видит один глаз: у несжатой стереопары это половина монитора.</summary>
    [JsonIgnore] public int ViewWidth => Content == ScreenContent.WideSideBySide ? Width / 2 : Width;
    [JsonIgnore] public double Aspect => (double)Math.Max(1, ViewWidth) / Math.Max(1, Height);
    [JsonIgnore] public double WidthMeters => DiagonalInches * 0.0254 * Aspect / Math.Sqrt(Aspect * Aspect + 1);
    [JsonIgnore] public double HeightMeters => WidthMeters / Aspect;
    [JsonIgnore] public double AngularWidth => AngleOf(WidthMeters);
    [JsonIgnore] public double AngularHeight => 2 * Math.Atan(HeightMeters / 2 / Math.Max(0.1, Distance)) * 180 / Math.PI;

    /// <summary>Сколько градусов занимает панель шириной w; у изогнутой это дуга, а не хорда.</summary>
    private double AngleOf(double w)
    {
        double d = Math.Max(0.1, Distance), curve = Math.Clamp(Curvature / 100, 0, 1);
        if (curve < 0.001) return 2 * Math.Atan(w / 2 / d) * 180 / Math.PI;
        double r = Math.Max(d / curve, w / (2 * Math.PI)), arc = w / 2 / r;
        double half = Math.Atan2(r * Math.Sin(arc), d - r * (1 - Math.Cos(arc)));
        return (half < 0 ? half + 2 * Math.PI : half) * 360 / Math.PI;
    }

    /// <summary>Подбирает диагональ так, чтобы экран занимал заданный угол по ширине.</summary>
    public void SetAngularWidth(double degrees)
    {
        double w = 2 * Distance * Math.Tan(Math.Min(170, degrees) * Math.PI / 360);
        if (Curvature > 0)
        {
            double low = 0, high = 2 * Math.PI * Distance;
            for (int i = 0; i < 40; i++) { w = (low + high) / 2; if (AngleOf(w) < degrees) low = w; else high = w; }
        }
        DiagonalInches = Math.Round(w * Math.Sqrt(Aspect * Aspect + 1) / Aspect / 0.0254, 1);
    }

    /// <summary>
    /// Чёткий размер: пиксель монитора равен пикселю очков. При масштабе Windows больше 100 % экран берётся мельче,
    /// чтобы текст остался того же размера, что на обычном мониторе.
    /// </summary>
    public void SetPixelPerfect(double fovDiagonal)
    {
        double w = Distance * ViewWidth * 100 / Math.Max(100, ScalePercent) * 2 * ScreenGeometry.TanHalfHorizontal(fovDiagonal) / ScreenGeometry.PanelWidth;
        DiagonalInches = Math.Round(w * Math.Sqrt(Aspect * Aspect + 1) / Aspect / 0.0254, 2);
    }

    /// <summary>Сколько пикселей монитора приходится на пиксель очков в центре экрана: больше 1 — мелкий текст теряется.</summary>
    public double TexelsPerPixel(double fovDiagonal, double zoomPercent = 100) =>
        ViewWidth / (WidthMeters / Math.Max(0.1, Distance) * ScreenGeometry.PanelWidth / (2 * ScreenGeometry.TanHalfHorizontal(fovDiagonal)) * zoomPercent / 100);

    private static readonly int[] ScaleSteps = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    /// <summary>
    /// Тот же экран, но монитор под ним плотнее: пикселей в density раз больше, масштаб Windows крупнее, размер в очках прежний.
    /// Буквам достаётся больше точек, чем пикселей у очков, поэтому при повороте головы они не идут лесенкой.
    /// </summary>
    public ScreenConfig Dense(double density)
    {
        var s = Clone();
        if (Source != ScreenSource.Virtual) return s;
        // Предел драйвера: 7680 по стороне и площадь 8K.
        double k = Math.Max(1, Math.Min(density, Math.Min(7680.0 / Math.Max(Width, Height), Math.Sqrt(7680.0 * 4320 / ((double)Width * Height)))));
        (s.Width, s.Height) = ((int)Math.Round(Width * k / 2) * 2, (int)Math.Round(Height * k / 2) * 2);
        s.ScalePercent = ScaleSteps.MinBy(p => Math.Abs(p - ScalePercent * k));
        return s;
    }

    public ScreenConfig Clone(bool newId = false)
    {
        var c = (ScreenConfig)MemberwiseClone();
        if (newId) c.Id = Guid.NewGuid().ToString("N");
        return c;
    }
}

/// <summary>Рабочее пространство: набор экранов плюс параметры изображения и слежения.</summary>
/// <summary>Готовые наборы «качество против нагрузки на видеокарту».</summary>
public enum LoadPreset { Quality, Balanced, Game }

public sealed class Workspace
{
    public string Name { get; set; } = "Основное";
    public List<ScreenConfig> Screens { get; set; } = [];
    public SpaceSurface Surface { get; set; } = SpaceSurface.Cylinder;

    public SpaceBackground Background { get; set; }
    /// <summary>Панорама 360° для фона «своя картинка».</summary>
    public string BackgroundImage { get; set; } = "";
    public double BackgroundBrightness { get; set; } = 50;

    public FollowMode Follow { get; set; } = FollowMode.Anchored;
    public double Smoothing { get; set; } = 30;
    public double PredictionMs { get; set; } = 20;
    public double FollowThreshold { get; set; } = 18;
    public double FollowSpeed { get; set; } = 3;
    public bool LockRoll { get; set; }
    public bool RecenterPitch { get; set; } = true;
    /// <summary>Учитывать смещение глаз при повороте головы вокруг шеи.</summary>
    public bool NeckModel { get; set; } = true;

    public StereoMode Stereo { get; set; } = StereoMode.Auto;
    public double IpdMm { get; set; } = 65;
    /// <summary>Поменять кадры левого и правого глаза местами: так бывает, если очки или кабель их перепутали.</summary>
    public bool SwapEyes { get; set; }
    /// <summary>Поле зрения по диагонали панели 16:10; у Beast — 58°.</summary>
    public double FovDiagonal { get; set; } = 58;
    public double Zoom { get; set; } = 100;
    /// <summary>Во сколько раз виртуальные мониторы плотнее пикселей очков; 0 — по видеокарте.</summary>
    public double Density { get; set; }
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }

    public double Brightness { get; set; } = 100;
    public double Contrast { get; set; } = 100;
    public double Saturation { get; set; } = 100;
    public double Gamma { get; set; } = 100;
    public double Warmth { get; set; }
    public double Sharpness { get; set; } = 25;
    /// <summary>Убирать красно-голубую кайму, которую ClearType оставляет у букв.</summary>
    public bool CleanText { get; set; } = true;
    public double DimUnfocused { get; set; }
    public bool FocusBorder { get; set; }
    public bool VSync { get; set; } = true;
    /// <summary>Кадр собирает сама Windows: разрывов не бывает, задержка больше примерно на кадр.</summary>
    public bool TearGuard { get; set; } = true;
    /// <summary>Рисовать каждый второй кадр очков.</summary>
    public bool HalfRate { get; set; }
    /// <summary>Сколько раз в секунду обновлять экраны, на которые не смотрят; 0 — каждый кадр.</summary>
    public int UnfocusedFps { get; set; }

    private static (double Density, int UnfocusedFps, bool HalfRate) LoadOf(LoadPreset preset) => preset switch
    {
        LoadPreset.Balanced => (1.5, 30, false),
        LoadPreset.Game => (1, 10, true),
        _ => (0, 0, false),
    };

    public void Apply(LoadPreset preset) => (Density, UnfocusedFps, HalfRate) = LoadOf(preset);

    /// <summary>null — значения выставлены вручную.</summary>
    [JsonIgnore] public LoadPreset? Preset => Enum.GetValues<LoadPreset>().Where(p => LoadOf(p) == (Density, UnfocusedFps, HalfRate)).Select(p => (LoadPreset?)p).FirstOrDefault();

    public Workspace Clone() => JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(this, ConfigStore.Json), ConfigStore.Json)!;

    /// <summary>
    /// Плотность для одного монитора, не выше cap: двух точек на пиксель очков хватает. Экрану, отодвинутому вдвое,
    /// они достаются и без уплотнения, а лишние пиксели только грузили бы видеокарту.
    /// </summary>
    public double FitDensity(ScreenConfig s, double cap)
    {
        double want = 2 / Math.Max(1, s.TexelsPerPixel(FovDiagonal, Zoom));
        return Math.Clamp(Math.Round(want * 2, MidpointRounding.AwayFromZero) / 2, 1, Math.Max(1, cap));
    }

    public Workspace Dense(double cap) => Dense(Densities(cap));

    public Dictionary<string, double> Densities(double cap)
    {
        var result = new Dictionary<string, double>();
        foreach (var s in Screens) result[s.Id] = FitDensity(s, cap);
        return result;
    }

    /// <summary>Пространство с настоящими разрешениями мониторов: для драйвера и рабочего стола Windows.</summary>
    public Workspace Dense(IReadOnlyDictionary<string, double> densities)
    {
        var w = Clone();
        w.Screens = [.. w.Screens.Select(s => s.Dense(densities.GetValueOrDefault(s.Id, 1)))];
        return w;
    }

    [JsonIgnore] public IEnumerable<ScreenConfig> VirtualScreens => Screens.Where(s => s.Enabled && s.Source == ScreenSource.Virtual);
}

public sealed class GlassesConfig
{
    public byte VideoMode { get; set; } = 0x36;
    public bool SetModeOnStart { get; set; } = true;
    public bool RestoreOnStop { get; set; } = true;
    public int ImuRateCode { get; set; } = 4;
    /// <summary>Смещение из версий до 0.8.2: оно могло быть угадано на голове, поэтому служит лишь начальной догадкой.</summary>
    public float[] GyroBias { get; set; } = [0, 0, 0];
    /// <summary>Калибровка, снятая с неподвижных очков; пусто — её ещё не было.</summary>
    public SavedGyro? Gyro { get; set; }

    /// <summary>Поправки мастера калибровки: масштаб поворота и наклон датчика, градусы.</summary>
    public float YawScale { get; set; } = 1;
    public float RollDeg { get; set; }
    [JsonIgnore] public SensorAdjustment Adjustment { get => new SensorAdjustment(YawScale, RollDeg).Normalized(); set => (YawScale, RollDeg) = (value.YawScale, value.RollDeg); }

    /// <summary>Режим 2D, к которому вернуться после 3D.</summary>
    public byte FlatMode { get; set; } = 0x33;
    /// <summary>Чем закончились шаги мастера калибровки.</summary>
    public List<CalibrationRecord> Calibrated { get; set; } = [];

    [JsonIgnore] public GyroCalibration Calibration => Gyro?.Read()
        ?? new(new(GyroBias[0], GyroBias[1], GyroBias[2]), default, 0, 0, 0, false);
}

public enum CalibrationStep { Gyro, Turn, View, Level, Motion, Depth }

/// <summary>Итог шага мастера: когда измерено и что получилось.</summary>
public sealed record CalibrationRecord(CalibrationStep Step, DateTime When, bool Good, string Text);

public sealed class SavedGyro
{
    public float[] Bias { get; set; } = [0, 0, 0];
    public float[] PerDegree { get; set; } = [0, 0, 0];
    public float Temperature { get; set; }
    public float Error { get; set; }
    public float PerDegreeError { get; set; }

    public static SavedGyro From(in GyroCalibration c) => new()
    {
        Bias = [c.Bias.X, c.Bias.Y, c.Bias.Z], PerDegree = [c.PerDegree.X, c.PerDegree.Y, c.PerDegree.Z],
        Temperature = c.Temperature, Error = c.Error, PerDegreeError = c.PerDegreeError,
    };

    /// <summary>null — запись испорчена, верить ей нельзя.</summary>
    public GyroCalibration? Read()
    {
        static bool Bad(float[]? v, float limit) => v is not { Length: 3 } || v.Any(x => !float.IsFinite(x) || Math.Abs(x) > limit);
        if (Bad(Bias, 0.2f) || Bad(PerDegree, 0.01f) || Bad([Temperature, 0, 0], 120) || !(Error is >= 0 and < 0.01f) || !(PerDegreeError is >= 0 and < 0.01f)) return null;
        return new(new(Bias[0], Bias[1], Bias[2]), new(PerDegree[0], PerDegree[1], PerDegree[2]), Temperature, Error, PerDegreeError, true);
    }
}

public sealed class GazeConfig
{
    /// <summary>Кнопки очков управляют курсором и экранами.</summary>
    // Legacy Buttons=true was automatic. Require explicit opt-in.
    [JsonPropertyName("UseGlassesClicks")]
    public bool Buttons { get; set; }
    public bool SwapClicks { get; set; }
    public double Smoothing { get; set; } = 50;
    public bool Hints { get; set; } = true;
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
    GazeCursor, GazeMove, GazeLeft, GazeRight, GazeHold, GazeTouch,
    ScreensCloser, ScreensFarther, NextPreset,
    Content3D, NextBackground,
}

public sealed class AppConfig
{
    public const int CurrentVersion = 2;
    /// <summary>У файлов до 0.4 стоит 1.</summary>
    public int Version { get; set; } = 1;
    public string ActiveWorkspace { get; set; } = "Основное";
    public List<Workspace> Workspaces { get; set; } = [];
    public GlassesConfig Glasses { get; set; } = new();
    public List<HotkeyConfig> Hotkeys { get; set; } = [];
    public BridgeConfig Bridge { get; set; } = new();
    public GazeConfig Gaze { get; set; } = new();
    public AudioConfig Audio { get; set; } = new();
    /// <summary>Показывать в пространстве и настоящие экраны этого компьютера.</summary>
    public bool ShowHostScreens { get; set; } = true;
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
        c.Bridge.Normalize();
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
        new() { Action = HotkeyAction.GazeCursor, Keys = "Ctrl+Alt+1" },
        new() { Action = HotkeyAction.GazeMove, Keys = "Ctrl+Alt+2" },
        new() { Action = HotkeyAction.GazeLeft, Keys = "Ctrl+Alt+3" },
        new() { Action = HotkeyAction.GazeRight, Keys = "Ctrl+Alt+4" },
        new() { Action = HotkeyAction.GazeHold, Keys = "Ctrl+Alt+5" },
        new() { Action = HotkeyAction.GazeTouch, Keys = "Ctrl+Alt+6" },
        new() { Action = HotkeyAction.ScreensCloser, Keys = "Ctrl+Alt+Home" },
        new() { Action = HotkeyAction.ScreensFarther, Keys = "Ctrl+Alt+End" },
        new() { Action = HotkeyAction.NextPreset, Keys = "Ctrl+Alt+P" },
        new() { Action = HotkeyAction.Content3D, Keys = "Ctrl+Alt+D" },
        new() { Action = HotkeyAction.NextBackground, Keys = "Ctrl+Alt+B" },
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
        if (VitureProtocol.VideoModes.All(m => m.Code != Glasses.FlatMode || m.Stereo)) Glasses.FlatMode = 0x33;
        Glasses.Calibrated ??= [];
        Glasses.Calibrated.RemoveAll(r => r?.Text is null || !Enum.IsDefined(r.Step));
        Audio ??= new();
        Audio.Normalize();
        Gaze ??= new();
        Gaze.Smoothing = Clamp(Gaze.Smoothing, 0, 100, 50);
        Bridge ??= new();
        Bridge.Normalize();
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
            w.Density = w.Density == 0 ? 0 : Clamp(w.Density, 1, 2, 0);
            w.PredictionMs = Clamp(w.PredictionMs, 0, 60, 20);
            w.Smoothing = Clamp(w.Smoothing, 0, 100, 30);
            w.BackgroundBrightness = Clamp(w.BackgroundBrightness, 5, 100, 50);
            w.BackgroundImage ??= "";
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

    /// <summary>
    /// Профили до 0.4 расставлялись на глаз и мельче пикселей очков. Один раз приводит их к чёткому размеру и ровным рядам
    /// и добавляет экраны компьютера. Возвращает true, если что-то изменилось.
    /// </summary>
    public bool Upgrade(Func<IReadOnlyList<ScreenConfig>> hostScreens)
    {
        if (Version >= CurrentVersion) return false;
        Version = CurrentVersion;
        foreach (var w in Workspaces)
        {
            foreach (var s in w.Screens.Where(s => s.Source == ScreenSource.Virtual)) s.SetPixelPerfect(w.FovDiagonal);
            SpaceLayout.Tidy(w.Screens, w.Surface);
            if (ShowHostScreens && w.Screens.All(s => s.Source != ScreenSource.Physical)) Layouts.AddHost(w.Screens, hostScreens(), w.Surface, w.FovDiagonal);
        }
        return true;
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
