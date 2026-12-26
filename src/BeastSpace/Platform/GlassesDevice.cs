using System.ComponentModel;
using System.Runtime.InteropServices;
using BeastSpace.Core;
using Microsoft.Win32.SafeHandles;

namespace BeastSpace.Platform;

/// <summary>Прямая связь с Beast по USB HID в Windows, без фирменных библиотек.</summary>
public sealed class GlassesDevice : HidGlasses
{
    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private readonly List<SafeFileHandle> _watched = [];
    // Windows дописывает к отчёту байт номера; у Beast он всегда ноль.
    private readonly byte[] _raw = new byte[VitureProtocol.ReportSize + 1];

    private GlassesDevice(SafeFileHandle handle, int productId, in GyroCalibration calibration, SensorAdjustment adjustment) : base(productId, calibration, adjustment)
    {
        _handle = handle;
        _stream = new FileStream(handle, FileAccess.ReadWrite, 0, true);
        Start();
    }

    public static GlassesDevice? TryOpen(GyroCalibration calibration, SensorAdjustment adjustment)
    {
        foreach (var (path, pid) in EnumerateHid())
        {
            if (!VitureProtocol.IsBeast(pid)) continue;
            var handle = CreateFileW(path, 0xC0000000, 3, 0, 3, 0x40000000, 0);
            if (handle.IsInvalid) { Log.Warn($"HID {pid:X4} не открылся: код {Marshal.GetLastWin32Error()}."); handle.Dispose(); continue; }
            if (!IsControlInterface(handle)) { handle.Dispose(); continue; }
            Log.Info($"Очки VITURE Beast подключены (35CA:{pid:X4}).");
            var device = new GlassesDevice(handle, pid, calibration, adjustment);
            device.WatchButtons();
            return device;
        }
        return null;
    }

    protected override int ReadReport(byte[] buffer)
    {
        int n = _stream.Read(_raw, 0, _raw.Length) - 1;
        if (n > 0) _raw.AsSpan(1, n).CopyTo(buffer);
        return n;
    }

    protected override async Task WriteReportAsync(byte[] report)
    {
        var raw = new byte[report.Length + 1];
        report.CopyTo(raw, 1);
        await _stream.WriteAsync(raw);
    }

    private readonly Lock _keysGate = new();
    private VolumeKeys? _keys;
    private long _consumerAt;

    public override Task HoldButtonsAsync(bool on)
    {
        lock (_keysGate)
        {
            if (on == _keys is not null || on && Closed) return Task.CompletedTask;
            _keys?.Dispose();
            _keys = on ? new VolumeKeys(() => Interlocked.Read(ref _consumerAt), up => OnReported(VitureProtocol.SystemVolume, up ? 1 : 0)) : null;
        }
        return Task.CompletedTask;
    }

    protected override void CloseReports()
    {
        HoldButtonsAsync(false);
        CancelIoEx(_handle, 0);
        lock (_watched) foreach (var h in _watched) if (!h.IsClosed) CancelIoEx(h, 0);
        _stream.Dispose();
        _handle.Dispose();
    }

    /// <summary>
    /// Кнопки громкости очки дублируют отдельным устройством (Consumer Control), и Windows меняет громкость сама. По времени его
    /// отчётов <see cref="VolumeKeys"/> отличает очки от настоящей клавиатуры. Первые отчёты попадают в журнал.
    /// </summary>
    private void WatchButtons()
    {
        foreach (var (path, pid) in EnumerateHid())
        {
            var handle = CreateFileW(path, 0x80000000, 3, 0, 3, 0, 0);
            if (handle.IsInvalid || Caps(handle) is not { UsagePage: 0x0C } caps) { handle.Dispose(); continue; }
            lock (_watched) _watched.Add(handle);
            new Thread(() =>
            {
                try
                {
                    var buffer = new byte[Math.Max(1, (int)caps.InputReportByteLength)];
                    using var stream = new FileStream(handle, FileAccess.Read, 0, false);
                    for (int i = 0, n; !Closed && (n = stream.Read(buffer, 0, buffer.Length)) > 0; i++)
                    {
                        Interlocked.Exchange(ref _consumerAt, System.Diagnostics.Stopwatch.GetTimestamp());
                        if (i < 200) Log.Info($"Кнопки 35CA:{pid:X4}: {Convert.ToHexString(buffer.AsSpan(0, n))}");
                    }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException or ArgumentException) { }
            }) { IsBackground = true, Name = "Кнопки очков" }.Start();
        }
    }

    /// <summary>Beast публикует несколько HID-интерфейсов; управляющий — с вендорской страницей 0xFF00 и отчётами 64 байта.</summary>
    private static bool IsControlInterface(SafeFileHandle handle) => Caps(handle) is
        { UsagePage: 0xFF00, InputReportByteLength: VitureProtocol.ReportSize + 1, OutputReportByteLength: VitureProtocol.ReportSize + 1 };

    private static unsafe HIDP_CAPS? Caps(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out nint data)) return null;
        try
        {
            HIDP_CAPS caps;
            return HidP_GetCaps(data, &caps) == 0x00110000 ? caps : null;
        }
        finally { HidD_FreePreparsedData(data); }
    }

    /// <summary>Все HID-устройства VITURE: путь и product id.</summary>
    public static unsafe List<(string Path, int ProductId)> EnumerateHid()
    {
        var result = new List<(string, int)>();
        HidD_GetHidGuid(out Guid guid);
        nint set = SetupDiGetClassDevsW(ref guid, null, 0, 0x12);
        if (set == -1) throw new Win32Exception();
        try
        {
            var iface = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)sizeof(SP_DEVICE_INTERFACE_DATA) };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, 0, ref guid, i, &iface); i++)
            {
                uint size;
                SetupDiGetDeviceInterfaceDetailW(set, &iface, null, 0, &size, 0);
                if (size < 8) continue;
                var buffer = new byte[size];
                fixed (byte* p = buffer)
                {
                    *(uint*)p = 8;
                    if (!SetupDiGetDeviceInterfaceDetailW(set, &iface, p, size, null, 0)) continue;
                    string path = new((char*)(p + 4));
                    int v = path.IndexOf("vid_35ca&pid_", StringComparison.OrdinalIgnoreCase);
                    if (v < 0 || path.Length < v + 17) continue;
                    result.Add((path, Convert.ToInt32(path.Substring(v + 13, 4), 16)));
                }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] private struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid guid; public uint flags; public nint reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public fixed ushort Counts[10];
    }

    [DllImport("hid")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid")] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out nint data);
    [DllImport("hid")] private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid")] private static extern unsafe int HidP_GetCaps(nint data, HIDP_CAPS* caps);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32")] private static extern bool CancelIoEx(SafeFileHandle handle, nint overlapped);
    [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint SetupDiGetClassDevsW(ref Guid cls, string? enumerator, nint hwnd, uint flags);
    [DllImport("setupapi")] private static extern unsafe bool SetupDiEnumDeviceInterfaces(nint set, nint info, ref Guid guid, uint index, SP_DEVICE_INTERFACE_DATA* data);
    [DllImport("setupapi", CharSet = CharSet.Unicode)] private static extern unsafe bool SetupDiGetDeviceInterfaceDetailW(nint set, SP_DEVICE_INTERFACE_DATA* data, byte* detail, uint size, uint* required, nint info);
    [DllImport("setupapi")] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
}
