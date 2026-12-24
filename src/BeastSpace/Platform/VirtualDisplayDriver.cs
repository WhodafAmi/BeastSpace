using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using BeastSpace.Core;

namespace BeastSpace.Platform;

public enum DriverState { NotInstalled, Disabled, Running, Problem }

/// <summary>
/// Установка и управление подписанным драйвером Virtual Display Driver (MIT), который встроен в exe.
/// Каждому монитору соответствует своё устройство: в подписанной сборке 24.12.24 один поток обработки на устройство,
/// и второй монитор на нём останавливает композитор Windows.
/// </summary>
public static unsafe class VirtualDisplayDriver
{
    private const string HardwareId = @"Root\MttVDD";
    private const string SettingsFolder = @"C:\VirtualDisplayDriver";
    private static readonly string SettingsPath = Path.Combine(SettingsFolder, "vdd_settings.xml");
    private static readonly string PackageFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BeastSpace");
    private static readonly string BackupPath = SettingsPath + ".before-beastspace";
    private static readonly string MarkerPath = Path.Combine(SettingsFolder, "beastspace.marker");
    private static Guid _displayClass = new("4D36E968-E325-11CE-BFC1-08002BE10318");

    public static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static DriverState State
    {
        get
        {
            var devices = Devices();
            if (devices.Count == 0) return DriverState.NotInstalled;
            if (devices.Any(d => d.Started)) return DriverState.Running;
            return devices.All(d => d.Disabled) ? DriverState.Disabled : DriverState.Problem;
        }
    }

    private readonly record struct Device(string InstanceId, bool Started, bool Disabled, uint Problem);

    private static List<Device> Devices()
    {
        var list = new List<Device>();
        ForEachDevice((set, data, status, problem) => list.Add(new(InstanceId(set, data), (status & DN_STARTED) != 0, problem == CM_PROB_DISABLED, problem)));
        return list.OrderBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void Install()
    {
        RequireAdministrator();
        if (Devices().Count > 0) return;
        if (!File.Exists(SettingsPath)) WriteSettings([new ScreenConfig()], "");
        AddDevice(ExtractPackage());
        File.WriteAllText(MarkerPath, "BeastSpace");
        Log.Info("Драйвер виртуальных мониторов установлен.");
    }

    private static void AddDevice(string folder)
    {
        string inf = Path.Combine(folder, "MttVDD.inf");
        nint set = SetupDiCreateDeviceInfoList(ref _displayClass, 0);
        if (set == -1) throw new Win32Exception();
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
            if (!SetupDiCreateDeviceInfoW(set, "MttVDD", ref _displayClass, null, 0, DICD_GENERATE_ID, &data)) throw new Win32Exception();
            byte[] ids = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, &data, SPDRP_HARDWAREID, ids, (uint)ids.Length)) throw new Win32Exception();
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, &data)) throw new Win32Exception();
            int reboot = 0;
            if (UpdateDriverForPlugAndPlayDevicesW(0, HardwareId, inf, 0, &reboot)) return;
            int error = Marshal.GetLastWin32Error();
            // Драйвер уже стоит и не новее: новое устройство получило его само.
            if (error == ERROR_NO_MORE_ITEMS) return;
            SetupDiCallClassInstaller(DIF_REMOVE, set, &data);
            throw error is ERROR_CANCELLED or unchecked((int)0xE000024B)
                ? new OperationCanceledException("Установка драйвера отменена в окне Windows.")
                : new Win32Exception(error);
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>Какое устройство изображает экран. Удаление одного монитора не должно сдвигать окна на остальных.</summary>
    private static readonly Dictionary<string, string> Assigned = [];

    /// <summary>Находит дисплей экрана по устройству: имя \\.\DISPLAYn Windows может сменить в любой момент.</summary>
    public static DisplayInfo? DisplayOf(ScreenConfig screen, IEnumerable<DisplayInfo> displays)
    {
        lock (Assigned)
        {
            if (!Assigned.TryGetValue(screen.Id, out string? device)) return null;
            var all = displays.Where(d => d.IsVirtual).OrderBy(d => d.Ordinal).ToList();
            if (all.FirstOrDefault(d => IsDevice(d, device)) is { } found) return found;
            // Windows не назвала устройство дисплея: остаётся порядок номеров.
            if (all.Any(d => d.DevicePath.Length > 0)) return null;
            return all.ElementAtOrDefault(Assigned.Values.Order(StringComparer.OrdinalIgnoreCase).ToList().IndexOf(device));
        }
    }

    private static bool IsDevice(DisplayInfo display, string instanceId) => display.DevicePath.Contains(instanceId.Replace('\\', '#') + "#", StringComparison.OrdinalIgnoreCase);

    private static List<string> Assign(IReadOnlyList<ScreenConfig> screens)
    {
        lock (Assigned)
        {
            var free = Devices().OrderByDescending(d => d.Started).ThenBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase).Select(d => d.InstanceId).ToList();
            foreach (string gone in Assigned.Where(a => screens.All(s => s.Id != a.Key) || !free.Contains(a.Value)).Select(a => a.Key).ToList()) Assigned.Remove(gone);
            foreach (string taken in Assigned.Values) free.Remove(taken);
            foreach (var s in screens)
            {
                if (Assigned.ContainsKey(s.Id)) continue;
                Assigned[s.Id] = free[0];
                free.RemoveAt(0);
            }
            return screens.Select(s => Assigned[s.Id]).ToList();
        }
    }

    /// <summary>
    /// Создаёт ровно столько виртуальных мониторов, сколько экранов в списке, и задаёт им режимы и масштаб.
    /// Уже работающие мониторы не перезапускаются. Места на рабочем столе расставляет вызывающий.
    /// </summary>
    public static List<DisplayInfo> Apply(IReadOnlyList<ScreenConfig> screens, string gpuName, Func<IReadOnlyList<DisplayInfo>, List<Placement>> arrange)
    {
        if (screens.Count == 0) { SetEnabled(false); return []; }
        if (screens.Count > VddSettings.MaxMonitors) throw new InvalidOperationException($"Поддерживается не больше {VddSettings.MaxMonitors} виртуальных мониторов.");
        RequireAdministrator();
        Install();

        // На ноутбуке с двумя видеокартами мониторы могут не работать на выбранной: тогда её выбирает Windows.
        if (_gpuRejected == gpuName) gpuName = "";
        if (TryApply(screens, gpuName, arrange, out string problem)) return VirtualDisplays();
        Log.Warn($"{problem} Устройства: {DescribeDevices()}. Дисплеи: {DisplayManager.Describe()}");
        if (gpuName.Length > 0)
        {
            Log.Info($"Повторяю без привязки к видеокарте {gpuName}.");
            bool better = TryApply(screens, "", arrange, out string second);
            if (better) { _gpuRejected = gpuName; return VirtualDisplays(); }
            Log.Warn($"{second} Устройства: {DescribeDevices()}. Дисплеи: {DisplayManager.Describe()}");
        }
        // Монитор с другим разрешением полезнее, чем никакого.
        var result = VirtualDisplays();
        return result.Count > 0 ? result : throw new InvalidOperationException($"{problem} Подробности: %LOCALAPPDATA%\\BeastSpace\\log.txt");
    }

    private static string? _gpuRejected;

    /// <summary>Для проверки: основные способы считаются неудачными, работают только запасные.</summary>
    public static bool TestFallbacks { get; set; }

    private static bool TryApply(IReadOnlyList<ScreenConfig> screens, string gpuName, Func<IReadOnlyList<DisplayInfo>, List<Placement>> arrange, out string problem)
    {
        if (!File.Exists(SettingsPath) || !VddSettings.Covers(File.ReadAllText(SettingsPath), screens, gpuName))
        {
            // Список режимов драйвер читает только при запуске устройства.
            Log.Info("Нужны новые режимы мониторов: перезапускаю их.");
            SetEnabled([]);
            WriteSettings(screens, gpuName);
        }
        for (int missing = screens.Count - Devices().Count; missing > 0; missing--) AddDevice(ExtractPackage());
        var devices = Assign(screens);
        SetEnabled(devices.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var current = WaitForDisplays(devices);
        if (current.Count == 0) { problem = "Windows не подключила ни одного виртуального монитора."; return false; }
        var wrong = Configure(screens, arrange);
        problem = current.Count < screens.Count ? $"Windows подключила {current.Count} из {screens.Count} виртуальных мониторов."
            : wrong.Count > 0 ? $"Режим не приняли: {string.Join(", ", wrong.Select(w => $"{w.Device} {w.Width}×{w.Height}@{w.Hz}"))}." : "";
        if (TestFallbacks && gpuName.Length > 0) problem = "Проверка запасного пути.";
        return problem.Length == 0;
    }

    private static string DescribeDevices() => string.Join(", ", Devices().Select(d => $"{d.InstanceId[(d.InstanceId.LastIndexOf('\\') + 1)..]} {(d.Started ? "работает" : d.Disabled ? "отключено" : "не работает")} (код {d.Problem})"));

    public static List<DisplayInfo> VirtualDisplays() =>
        DisplayManager.GetDisplays().Where(d => d.IsVirtual).OrderBy(d => d.Ordinal).ToList();

    public static void SetEnabled(bool enabled) => SetEnabled(enabled ? Devices().Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase) : []);

    /// <summary>Включает перечисленные устройства и отключает остальные; те, что уже в нужном состоянии, не трогает.</summary>
    private static void SetEnabled(HashSet<string> wanted)
    {
        int changed = 0;
        ForEachDevice((set, data, _, problem) =>
        {
            bool enabled = wanted.Contains(InstanceId(set, data));
            if (enabled == (problem != CM_PROB_DISABLED)) return;
            RequireAdministrator();
            Switch(set, data, enabled);
            changed++;
        });
        if (changed > 0) Log.Info($"Виртуальных мониторов включено: {wanted.Count}.");
    }

    /// <summary>Включает или отключает устройство. Сразу после смены раскладки Windows иногда отказывает, поэтому есть повторы и запасной путь.</summary>
    private static void Switch(nint set, SP_DEVINFO_DATA* data, bool enable)
    {
        int error = 0, fallback = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) Thread.Sleep(500);
            var p = new SP_PROPCHANGE_PARAMS
            {
                cbSize = (uint)sizeof(SP_CLASSINSTALL_HEADER), installFunction = DIF_PROPERTYCHANGE,
                stateChange = enable ? DICS_ENABLE : DICS_DISABLE, scope = DICS_FLAG_GLOBAL,
            };
            if (!TestFallbacks && SetupDiSetClassInstallParamsW(set, data, &p, (uint)sizeof(SP_PROPCHANGE_PARAMS)) && SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, data)) return;
            error = Marshal.GetLastWin32Error();
            fallback = enable ? CM_Enable_DevNode(data->DevInst, 0) : CM_Disable_DevNode(data->DevInst, 0);
            if (fallback == 0) { Log.Info($"Монитор {(enable ? "включён" : "отключён")} запасным путём (основной: код {error})."); return; }
        }
        uint status = 0, problem = 0;
        CM_Get_DevNode_Status(&status, &problem, data->DevInst, 0);
        string details = $"коды {error}/{fallback}, состояние 0x{status:X}, проблема {problem}";
        if (enable) throw new InvalidOperationException($"Windows не включила виртуальный монитор ({details}).");
        // Лишний монитор на рабочем столе хуже, чем повторное создание устройства в следующий раз.
        if (!SetupDiCallClassInstaller(DIF_REMOVE, set, data)) throw new InvalidOperationException($"Windows не отключила виртуальный монитор ({details}, удаление: код {Marshal.GetLastWin32Error()}).");
        Log.Warn($"Виртуальный монитор не отключался ({details}) и удалён: при следующем запуске создастся заново.");
    }

    /// <summary>Полностью убирает устройство и пакет драйвера, возвращает чужие настройки, если они были.</summary>
    public static void Uninstall()
    {
        RequireAdministrator();
        var infs = new List<string>();
        ForEachDevice((set, data, _, _) =>
        {
            if (InfName(set, data) is { } inf) infs.Add(inf);
            if (!SetupDiCallClassInstaller(DIF_REMOVE, set, data)) throw new Win32Exception();
        }, includeAbsent: true);
        foreach (string inf in infs.Distinct())
            if (!SetupUninstallOEMInfW(inf, SUOI_FORCEDELETE, 0)) Log.Warn($"Пакет {inf} не удалён: код {Marshal.GetLastWin32Error()}.");
        if (File.Exists(BackupPath)) File.Move(BackupPath, SettingsPath, true);
        else if (File.Exists(MarkerPath)) File.Delete(SettingsPath);
        File.Delete(MarkerPath);
        if (Directory.Exists(SettingsFolder) && !Directory.EnumerateFileSystemEntries(SettingsFolder).Any()) Directory.Delete(SettingsFolder);
        if (Directory.Exists(PackageFolder)) Directory.Delete(PackageFolder, true);
        DesktopPlan.Restore();
        Log.Info("Драйвер виртуальных мониторов удалён.");
    }

    private static List<Placement> Configure(IReadOnlyList<ScreenConfig> screens, Func<IReadOnlyList<DisplayInfo>, List<Placement>> arrange)
    {
        var places = arrange(DisplayManager.GetDisplays());
        var wrong = DisplayManager.Arrange(places);
        var displays = DisplayManager.GetDisplays();
        foreach (var s in screens)
        {
            if (DisplayOf(s, displays) is not { } d) continue;
            int actual = DisplayManager.SetScale(d.DeviceName, s.ScalePercent);
            if (actual != s.ScalePercent) Log.Warn($"{s.Name}: масштаб {s.ScalePercent}% недоступен, установлен {actual}%.");
        }
        return wrong;
    }

    private static List<DisplayInfo> WaitForDisplays(List<string> devices)
    {
        int count = devices.Count;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        bool extended = false;
        while (true)
        {
            var list = VirtualDisplays();
            if (list.Count == count && (list.Any(d => d.DevicePath.Length == 0) || devices.All(id => list.Any(d => IsDevice(d, id))))) return list;
            if (!extended && DateTime.UtcNow > deadline.AddSeconds(-10))
            {
                // Windows могла запомнить другую топологию для этого набора дисплеев.
                extended = true;
                try { DisplayManager.ExtendDesktop(); }
                catch (Win32Exception e) { Log.Warn($"Режим «Расширить» не включился: {e.Message} ({e.NativeErrorCode})"); }
            }
            if (DateTime.UtcNow > deadline) return list.Take(count).ToList();
            Thread.Sleep(150);
        }
    }

    private static void WriteSettings(IReadOnlyList<ScreenConfig> screens, string gpuName)
    {
        Directory.CreateDirectory(SettingsFolder);
        if (File.Exists(SettingsPath) && !File.Exists(MarkerPath) && !File.Exists(BackupPath)) File.Copy(SettingsPath, BackupPath);
        File.WriteAllText(SettingsPath, VddSettings.Build(screens, gpuName));
    }

    private static string ExtractPackage()
    {
        // Папка доступна на запись только администраторам: файлы драйвера не должны подменяться.
        string folder = Path.Combine(PackageFolder, "driver");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "MttVDD.inf", "MttVDD.cat", "MttVDD.dll" })
        {
            using var source = typeof(VirtualDisplayDriver).Assembly.GetManifestResourceStream("driver/" + name)
                ?? throw new InvalidOperationException($"В exe нет файла {name}.");
            using var target = File.Create(Path.Combine(folder, name));
            source.CopyTo(target);
        }
        return folder;
    }

    private static void RequireAdministrator()
    {
        if (!IsAdministrator) throw new UnauthorizedAccessException("Для виртуальных мониторов запустите BeastSpace от имени администратора.");
    }

    private delegate void DeviceVisitor(nint set, SP_DEVINFO_DATA* data, uint status, uint problem);

    /// <param name="includeAbsent">Обойти и записи об удалённых устройствах: включать и отключать их нельзя, только стереть.</param>
    private static void ForEachDevice(DeviceVisitor visit, bool includeAbsent = false)
    {
        nint set = SetupDiGetClassDevsW(ref _displayClass, null, 0, 0);
        if (set == -1) throw new Win32Exception();
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
            var buffer = new byte[2048];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, &data); i++)
            {
                if (!SetupDiGetDeviceRegistryPropertyW(set, &data, SPDRP_HARDWAREID, null, buffer, (uint)buffer.Length, null)) continue;
                if (!Encoding.Unicode.GetString(buffer).Split('\0').Contains(HardwareId, StringComparer.OrdinalIgnoreCase)) continue;
                uint status = 0, problem = 0;
                if (CM_Get_DevNode_Status(&status, &problem, data.DevInst, 0) != 0 && !includeAbsent) continue;
                visit(set, &data, status, problem);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static string InstanceId(nint set, SP_DEVINFO_DATA* data)
    {
        char* id = stackalloc char[200];
        return SetupDiGetDeviceInstanceIdW(set, data, id, 200, null) ? new string(id) : throw new Win32Exception();
    }

    private static string? InfName(nint set, SP_DEVINFO_DATA* data)
    {
        var key = new DEVPROPKEY { fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), pid = 5 };
        var buffer = new byte[512];
        uint type;
        return SetupDiGetDevicePropertyW(set, data, &key, &type, buffer, (uint)buffer.Length, null, 0)
            ? Encoding.Unicode.GetString(buffer).Split('\0')[0] : null;
    }

    private const uint DN_STARTED = 8, CM_PROB_DISABLED = 22, DICD_GENERATE_ID = 1, SPDRP_HARDWAREID = 1;
    private const uint DIF_REMOVE = 5, DIF_PROPERTYCHANGE = 0x12, DIF_REGISTERDEVICE = 0x19;
    private const uint DICS_ENABLE = 1, DICS_DISABLE = 2, DICS_FLAG_GLOBAL = 1, SUOI_FORCEDELETE = 1;
    private const int ERROR_CANCELLED = 1223, ERROR_NO_MORE_ITEMS = 259;

    [StructLayout(LayoutKind.Sequential)] private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct SP_CLASSINSTALL_HEADER { public uint cbSize, installFunction; }
    [StructLayout(LayoutKind.Sequential)] private struct SP_PROPCHANGE_PARAMS { public uint cbSize, installFunction, stateChange, scope, hwProfile; }
    [StructLayout(LayoutKind.Sequential)] private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("setupapi", SetLastError = true)] private static extern nint SetupDiCreateDeviceInfoList(ref Guid cls, nint hwnd);
    [DllImport("setupapi", SetLastError = true)] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiCreateDeviceInfoW(nint set, string name, ref Guid cls, string? description, nint hwnd, uint flags, SP_DEVINFO_DATA* data);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiSetDeviceRegistryPropertyW(nint set, SP_DEVINFO_DATA* data, uint property, byte[] buffer, uint size);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceRegistryPropertyW(nint set, SP_DEVINFO_DATA* data, uint property, uint* type, byte[] buffer, uint size, uint* required);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDevicePropertyW(nint set, SP_DEVINFO_DATA* data, DEVPROPKEY* key, uint* type, byte[] buffer, uint size, uint* required, uint flags);
    [DllImport("setupapi", SetLastError = true)] private static extern bool SetupDiCallClassInstaller(uint function, nint set, SP_DEVINFO_DATA* data);
    [DllImport("setupapi", SetLastError = true)] private static extern bool SetupDiSetClassInstallParamsW(nint set, SP_DEVINFO_DATA* data, SP_PROPCHANGE_PARAMS* p, uint size);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint SetupDiGetClassDevsW(ref Guid cls, string? enumerator, nint hwnd, uint flags);
    [DllImport("setupapi", SetLastError = true)] private static extern bool SetupDiEnumDeviceInfo(nint set, uint index, SP_DEVINFO_DATA* data);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupUninstallOEMInfW(string inf, uint flags, nint reserved);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInstanceIdW(nint set, SP_DEVINFO_DATA* data, char* id, uint size, uint* required);
    [DllImport("newdev", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool UpdateDriverForPlugAndPlayDevicesW(nint hwnd, string hardwareId, string inf, uint flags, int* reboot);
    [DllImport("cfgmgr32")] private static extern int CM_Enable_DevNode(uint devInst, uint flags);
    [DllImport("cfgmgr32")] private static extern int CM_Disable_DevNode(uint devInst, uint flags);
    [DllImport("cfgmgr32")] private static extern int CM_Get_DevNode_Status(uint* status, uint* problem, uint devInst, uint flags);
}
