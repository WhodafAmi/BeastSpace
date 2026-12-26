using BeastSpace.Core;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BeastSpace.Platform;

public sealed record DisplayInfo(string DeviceName, string FriendlyName, string AdapterName, int X, int Y, int Width, int Height, int Hz, bool Primary, bool IsVirtual, int CloneCount, string DevicePath = "")
{
    public bool IsGlasses => FriendlyName.Contains("VITURE", StringComparison.OrdinalIgnoreCase);
    public bool IsHost => !IsVirtual && !IsGlasses;
    public int Ordinal => int.TryParse(DeviceName.AsSpan(DeviceName.LastIndexOf('Y') + 1), out int n) ? n : 0;
    public string Title => $"{(FriendlyName.Length > 0 ? FriendlyName : AdapterName)} · {Width}×{Height} · {Hz} Гц ({DeviceName.TrimStart('\\', '.')})";
}

/// <summary>Перечисление дисплеев Windows, видеорежимы, положение и масштаб.</summary>
/// <summary>Желаемый режим и место дисплея на рабочем столе.</summary>
public readonly record struct Placement(string Device, int Width, int Height, int Hz, int X, int Y, bool KeepMode = false);

public static unsafe class DisplayManager
{
    public static List<DisplayInfo> GetDisplays()
    {
        var names = GetTargetNames();
        var result = new List<DisplayInfo>();
        var adapter = new DISPLAY_DEVICE { cb = sizeof(DISPLAY_DEVICE) };
        for (uint i = 0; EnumDisplayDevicesW(null, i, &adapter, 0); i++)
        {
            if ((adapter.StateFlags & 1) == 0) continue;
            string device = new(adapter.DeviceName);
            string id = new(adapter.DeviceID);
            string adapterName = new(adapter.DeviceString);
            var mode = NewMode();
            if (!EnumDisplaySettingsExW(device, ENUM_CURRENT_SETTINGS, &mode, 0)) continue;
            names.TryGetValue(device, out var info);
            bool isVirtual = id.Contains("MttVDD", StringComparison.OrdinalIgnoreCase);
            result.Add(new DisplayInfo(device, info.Name ?? "", adapterName, mode.dmPositionX, mode.dmPositionY,
                (int)mode.dmPelsWidth, (int)mode.dmPelsHeight, (int)mode.dmDisplayFrequency,
                (adapter.StateFlags & 4) != 0, isVirtual, Math.Max(1, info.Count), info.Path ?? ""));
        }
        return result;
    }

    public static DisplayInfo? FindGlasses(IEnumerable<DisplayInfo> displays, string preferred)
    {
        var all = displays.ToList();
        return all.FirstOrDefault(d => preferred.Length > 0 && d.DeviceName == preferred && !d.IsVirtual)
            ?? all.FirstOrDefault(d => d.IsGlasses);
    }

    /// <summary>Готовит режим и положение; изменения вступают в силу после <see cref="Commit"/>.</summary>
    public static void Stage(string device, int width, int height, int hz, int x, int y)
    {
        var m = NewMode();
        m.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        m.dmPelsWidth = (uint)width;
        m.dmPelsHeight = (uint)height;
        m.dmDisplayFrequency = (uint)hz;
        m.dmPositionX = x;
        m.dmPositionY = y;
        int r = ChangeDisplaySettingsExW(device, &m, 0, CDS_UPDATEREGISTRY | CDS_NORESET, 0);
        if (r != 0) throw new InvalidOperationException($"{device} не принимает режим {width}×{height}@{hz} (код {r}).");
    }

    /// <summary>
    /// Ставит режимы и места всем дисплеям одной сменой раскладки: каждая лишняя смена — это мигание и звук подключения.
    /// Если SetDisplayConfig не справился, пробует старый способ. Возвращает дисплеи, которые режим не приняли.
    /// </summary>
    public static List<Placement> Arrange(IReadOnlyList<Placement> places)
    {
        if (IsArranged(places)) return [];
        if (!VirtualDisplayDriver.TestFallbacks)
        {
            int r = ApplyConfig(places);
            var left = WaitForModes(places);
            Log.Info($"Раскладка: код {r}, не приняли режим: {left.Count} из {places.Count}.");
            if (r == 0 && left.Count == 0) return left;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) Thread.Sleep(400);
            try
            {
                foreach (var p in places) Stage(p.Device, p.Width, p.Height, p.Hz, p.X, p.Y);
                Commit();
                if (WaitForModes(places) is { Count: 0 } done) return done;
            }
            catch (InvalidOperationException e) { Log.Warn($"Режимы мониторов, попытка {attempt + 1}: {e.Message}"); }
        }
        return WaitForModes(places);
    }

    /// <summary>Все дисплеи уже стоят как надо: менять раскладку не нужно.</summary>
    public static bool IsArranged(IReadOnlyList<Placement> places)
    {
        var now = GetDisplays().ToDictionary(d => d.DeviceName);
        return places.All(p => now.TryGetValue(p.Device, out var d) && (d.X, d.Y, d.Width, d.Height) == (p.X, p.Y, p.Width, p.Height) && Math.Abs(d.Hz - p.Hz) <= 1);
    }

    private static List<Placement> WaitForModes(IReadOnlyList<Placement> places)
    {
        for (int i = 0; ; i++)
        {
            var now = GetDisplays().ToDictionary(d => d.DeviceName);
            var wrong = places.Where(p => !now.TryGetValue(p.Device, out var d) || d.Width != p.Width || d.Height != p.Height || Math.Abs(d.Hz - p.Hz) > 1).ToList();
            if (wrong.Count == 0 || i == 10) return wrong;
            Thread.Sleep(100);
        }
    }

    private static int ApplyConfig(IReadOnlyList<Placement> places)
    {
        var (paths, modes) = QueryConfig();
        if (paths.Length == 0) return -1;
        for (int i = 0; i < paths.Length; i++)
        {
            string device = SourceName(paths[i]);
            if (places.FirstOrDefault(p => p.Device == device) is not { Device: not null } place || paths[i].sourceModeIdx >= modes.Length) continue;
            ref var mode = ref modes[paths[i].sourceModeIdx];
            (mode.width, mode.height, mode.x, mode.y) = ((uint)place.Width, (uint)place.Height, place.X, place.Y);
            // У настоящих дисплеев меняется только место: их точная частота должна остаться прежней.
            if (place.KeepMode) continue;
            // Подробности сигнала Windows подберёт сама по частоте, но прогрессивную развёртку требует указать, иначе код 87.
            paths[i].targetModeIdx = uint.MaxValue;
            (paths[i].refreshNum, paths[i].refreshDen, paths[i].scanLine) = ((uint)place.Hz, 1, SCANLINE_PROGRESSIVE);
        }
        fixed (PATH_INFO* pp = paths) fixed (MODE_INFO* pm = modes)
            return SetDisplayConfig((uint)paths.Length, pp, (uint)modes.Length, pm, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES | SDC_SAVE);
    }

    /// <summary>Сведения для журнала: по ним видно, почему дисплей не принял режим.</summary>
    public static string Describe()
    {
        var lines = GetDisplays().Select(d =>
        {
            int modes = 0;
            var m = NewMode();
            while (EnumDisplaySettingsExW(d.DeviceName, (uint)modes, &m, 0)) modes++;
            return $"{d.DeviceName} «{d.FriendlyName}» {d.Width}×{d.Height}@{d.Hz} ({d.X},{d.Y}) {d.AdapterName}{(d.Primary ? ", основной" : "")}{(d.IsVirtual ? ", виртуальный" : "")}{(d.CloneCount > 1 ? ", дублируется" : "")}, режимов {modes}";
        });
        return string.Join("; ", lines);
    }

    public static void Commit()
    {
        int r = ChangeDisplaySettingsExW(null, null, 0, 0, 0);
        if (r != 0) throw new InvalidOperationException($"Windows не применила раскладку дисплеев (код {r}).");
    }

    public static readonly ModeKeeper Modes = new();

    /// <summary>Выбирает на очках режим с наибольшей частотой при наибольшем разрешении. true — раскладка менялась, список дисплеев надо прочитать заново.</summary>
    public static bool UseBestMode(DisplayInfo display)
    {
        var best = NewMode();
        var m = NewMode();
        for (uint i = 0; EnumDisplaySettingsExW(display.DeviceName, i, &m, 0); i++)
        {
            if (m.dmBitsPerPel < 32) continue;
            if ((long)m.dmPelsWidth * m.dmPelsHeight * 1000 + m.dmDisplayFrequency
                > (long)best.dmPelsWidth * best.dmPelsHeight * 1000 + best.dmDisplayFrequency) best = m;
        }
        if (best.dmPelsWidth == 0 || (best.dmPelsWidth == display.Width && best.dmPelsHeight == display.Height && best.dmDisplayFrequency <= display.Hz + 1)) return false;
        string mode = $"{best.dmPelsWidth}×{best.dmPelsHeight}@{best.dmDisplayFrequency}";
        int attempt = Modes.Try(display.DeviceName, mode, DateTime.UtcNow);
        if (attempt == 0) return false;
        Log.Info($"Дисплей очков: {display.Width}×{display.Height}@{display.Hz}, ставлю {mode}, попытка {attempt} из {ModeKeeper.Limit}.");
        try
        {
            Stage(display.DeviceName, (int)best.dmPelsWidth, (int)best.dmPelsHeight, (int)best.dmDisplayFrequency, display.X, display.Y);
            Commit();
            return true;
        }
        catch (InvalidOperationException e) { Log.Warn($"Дисплей очков: {e.Message}"); return false; }
    }

    /// <summary>Переводит Windows из «Дублировать» в «Расширить».</summary>
    public static void ExtendDesktop()
    {
        int r = SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
        if (r != 0) throw new Win32Exception(r);
    }

    private static readonly int[] ScaleSteps = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    /// <summary>Текущий масштаб Windows в процентах.</summary>
    public static int GetScale(string device)
    {
        foreach (var p in QueryPaths())
        {
            if (SourceName(p) != device) continue;
            var get = new DPI_SCALE_GET { header = { type = -3, size = (uint)sizeof(DPI_SCALE_GET), adapterId = p.sourceAdapterId, id = p.sourceId } };
            return DisplayConfigGetDeviceInfo(&get.header) == 0 ? ScaleSteps[Math.Clamp(get.curScaleRel - get.minScaleRel, 0, ScaleSteps.Length - 1)] : 100;
        }
        return 100;
    }

    /// <summary>Масштаб Windows для одного монитора. Возвращает фактически установленный процент.</summary>
    public static int SetScale(string device, int percent)
    {
        foreach (var p in QueryPaths())
        {
            if (SourceName(p) != device) continue;
            var get = new DPI_SCALE_GET { header = { type = -3, size = (uint)sizeof(DPI_SCALE_GET), adapterId = p.sourceAdapterId, id = p.sourceId } };
            if (DisplayConfigGetDeviceInfo(&get.header) != 0) return 0;
            int recommended = -get.minScaleRel;
            int wanted = Array.FindIndex(ScaleSteps, s => s >= percent);
            if (wanted < 0) wanted = ScaleSteps.Length - 1;
            int rel = Math.Clamp(wanted - recommended, get.minScaleRel, get.maxScaleRel);
            if (rel != get.curScaleRel)
            {
                var set = new DPI_SCALE_SET { header = { type = -4, size = (uint)sizeof(DPI_SCALE_SET), adapterId = p.sourceAdapterId, id = p.sourceId }, scaleRel = rel };
                int r = DisplayConfigSetDeviceInfo(&set.header);
                if (r != 0) throw new Win32Exception(r);
            }
            return ScaleSteps[Math.Clamp(recommended + rel, 0, ScaleSteps.Length - 1)];
        }
        return 0;
    }

    private static Dictionary<string, (string Name, int Count, string Path)> GetTargetNames()
    {
        var result = new Dictionary<string, (string, int, string)>();
        foreach (var p in QueryPaths())
        {
            var t = new TARGET_NAME { header = { type = 2, size = (uint)sizeof(TARGET_NAME), adapterId = p.targetAdapterId, id = p.targetId } };
            string name = DisplayConfigGetDeviceInfo(&t.header) == 0 ? new string(t.monitorFriendlyDeviceName) : "";
            string source = SourceName(p);
            if (source.Length == 0) continue;
            result[source] = result.TryGetValue(source, out var old)
                ? (old.Item1.Length == 0 ? name : name.Length == 0 ? old.Item1 : $"{old.Item1} + {name}", old.Item2 + 1, old.Item3)
                : (name, 1, AdapterPath(p.targetAdapterId));
        }
        return result;
    }

    private static string SourceName(in PATH_INFO p)
    {
        var s = new SOURCE_NAME { header = { type = 1, size = (uint)sizeof(SOURCE_NAME), adapterId = p.sourceAdapterId, id = p.sourceId } };
        return DisplayConfigGetDeviceInfo(&s.header) == 0 ? new string(s.viewGdiDeviceName) : "";
    }

    /// <summary>Путь устройства адаптера: в отличие от \\.\DISPLAYn он не меняется, когда Windows перенумеровывает дисплеи.</summary>
    private static string AdapterPath(long adapterId)
    {
        var a = new ADAPTER_NAME { header = { type = 4, size = (uint)sizeof(ADAPTER_NAME), adapterId = adapterId } };
        return DisplayConfigGetDeviceInfo(&a.header) == 0 ? new string(a.adapterDevicePath) : "";
    }

    private static PATH_INFO[] QueryPaths() => QueryConfig().Paths;

    private static (PATH_INFO[] Paths, MODE_INFO[] Modes) QueryConfig()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            uint pathCount, modeCount;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != 0) return ([], []);
            var paths = new PATH_INFO[pathCount];
            var modes = new MODE_INFO[modeCount];
            int r;
            fixed (PATH_INFO* pp = paths) fixed (MODE_INFO* pm = modes)
                r = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, pp, &modeCount, pm, null);
            if (r == 0) return (paths[..(int)pathCount], modes[..(int)modeCount]);
            if (r != ERROR_INSUFFICIENT_BUFFER) return ([], []);
        }
        return ([], []);
    }

    private static DEVMODE NewMode() => new() { dmSize = (ushort)sizeof(DEVMODE) };

    private const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;
    private const uint DM_POSITION = 0x20, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    private const uint CDS_UPDATEREGISTRY = 1, CDS_NORESET = 0x10000000;
    private const uint QDC_ONLY_ACTIVE_PATHS = 2, SDC_APPLY = 0x80, SDC_TOPOLOGY_EXTEND = 4;
    private const uint SDC_USE_SUPPLIED = 0x20, SDC_SAVE = 0x200, SDC_ALLOW_CHANGES = 0x400, SCANLINE_PROGRESSIVE = 1;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        public fixed char DeviceName[32];
        public fixed char DeviceString[128];
        public uint StateFlags;
        public fixed char DeviceID[128];
        public fixed char DeviceKey[128];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        public fixed char dmDeviceName[32];
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        public fixed char dmFormName[32];
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PATH_INFO
    {
        public long sourceAdapterId;
        public uint sourceId, sourceModeIdx, sourceStatus;
        public long targetAdapterId;
        public uint targetId, targetModeIdx, outputTechnology, rotation, scaling, refreshNum, refreshDen, scanLine;
        public int targetAvailable;
        public uint targetStatus, flags;
    }

    /// <summary>DISPLAYCONFIG_MODE_INFO; поля после adapterId верны только для режима источника.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct MODE_INFO
    {
        [FieldOffset(16)] public uint width;
        [FieldOffset(20)] public uint height;
        [FieldOffset(28)] public int x;
        [FieldOffset(32)] public int y;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HEADER { public int type; public uint size; public long adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SOURCE_NAME { public HEADER header; public fixed char viewGdiDeviceName[32]; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ADAPTER_NAME { public HEADER header; public fixed char adapterDevicePath[128]; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TARGET_NAME
    {
        public HEADER header;
        public uint flags, outputTechnology;
        public ushort edidManufactureId, edidProductCodeId;
        public uint connectorInstance;
        public fixed char monitorFriendlyDeviceName[64];
        public fixed char monitorDevicePath[128];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DPI_SCALE_GET { public HEADER header; public int minScaleRel, curScaleRel, maxScaleRel; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DPI_SCALE_SET { public HEADER header; public int scaleRel; }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string? device, uint index, DISPLAY_DEVICE* info, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsExW(string device, uint mode, DEVMODE* dm, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string? device, DEVMODE* dm, nint hwnd, uint flags, nint param);
    [DllImport("user32")] private static extern int GetDisplayConfigBufferSizes(uint flags, uint* paths, uint* modes);
    [DllImport("user32")] private static extern int QueryDisplayConfig(uint flags, uint* pathCount, PATH_INFO* paths, uint* modeCount, MODE_INFO* modes, void* topology);
    [DllImport("user32")] private static extern int DisplayConfigGetDeviceInfo(HEADER* header);
    [DllImport("user32")] private static extern int DisplayConfigSetDeviceInfo(HEADER* header);
    [DllImport("user32")] private static extern int SetDisplayConfig(uint pathCount, void* paths, uint modeCount, void* modes, uint flags);
}
