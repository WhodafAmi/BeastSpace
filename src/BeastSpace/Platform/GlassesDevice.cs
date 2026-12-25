using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BeastSpace.Core;
using Microsoft.Win32.SafeHandles;

namespace BeastSpace.Platform;

/// <summary>Снимок состояния очков для интерфейса.</summary>
public sealed record GlassesState(string Firmware, int Brightness, int Volume, int Film, int DutyCycle, int Dof, int SideMode, int Size, int Distance, int VideoMode, bool? Worn);

public readonly record struct HeadPose(Quaternion Orientation, Vector3 AngularVelocity, long Ticks, bool Valid);

/// <summary>Очки, с которыми можно работать независимо от того, к какому компьютеру они подключены.</summary>
public abstract class GlassesLink : IDisposable
{
    public abstract int ProductId { get; }
    public abstract double ImuRate { get; }
    public abstract bool ImuRunning { get; }
    public abstract float Temperature { get; }
    public abstract bool BiasReady { get; }
    public abstract Vector3 GyroBias { get; }
    public abstract HeadPose Pose { get; }

    public event Action? Disconnected;
    /// <summary>Изменение, сделанное кнопками на самих очках: id отчёта и новое значение.</summary>
    public event Action<ushort, int>? Reported;
    protected void OnDisconnected() => Disconnected?.Invoke();
    protected void OnReported(ushort id, int value) => Reported?.Invoke(id, value);

    public abstract Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800);
    public abstract Task<bool> StartImuAsync(int rateCode);
    public abstract void Recalibrate();
    public abstract void Dispose();

    /// <summary>−1, если очки не ответили или не знают такой настройки.</summary>
    public async Task<int> GetAsync(ushort id) => await RequestAsync(id, []) is { Status: 0 } r ? r.Value : -1;

    /// <summary>Возвращает false, только если очки явно отказали: часть команд они выполняют без ответа.</summary>
    public async Task<bool> SetAsync(ushort id, params byte[] payload)
    {
        var r = await RequestAsync(id, payload);
        if (r is { Status: not 0 } bad) { Log.Warn($"Очки отклонили 0x{id:X4} [{string.Join(' ', payload)}]: код {bad.Status}."); return false; }
        return true;
    }

    public async Task<GlassesState> ReadStateAsync()
    {
        var fw = await RequestAsync(VitureProtocol.GetFirmware, []);
        int wear = await GetAsync(VitureProtocol.GetWear);
        return new GlassesState(
            fw is { Status: 0 } f ? VitureProtocol.ReadText(f) : "нет ответа",
            await GetAsync(VitureProtocol.GetBrightness), await GetAsync(VitureProtocol.GetVolume),
            await GetAsync(VitureProtocol.GetFilm), await GetAsync(VitureProtocol.GetDutyCycle),
            await GetAsync(VitureProtocol.GetDof), await GetAsync(VitureProtocol.GetSideMode),
            await GetAsync(VitureProtocol.GetSize), await GetAsync(VitureProtocol.GetDistance),
            await GetAsync(VitureProtocol.GetNativeDisplayMode), wear < 0 ? null : wear == 1);
    }
}

/// <summary>Прямая связь с Beast по USB HID, без фирменных библиотек. Датчики читаются отдельным потоком.</summary>
public sealed class GlassesDevice : GlassesLink
{
    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private readonly Thread _reader;
    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<VitureFrame>> _waiting = new();
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private readonly HeadFusion _fusion = new();
    private readonly Lock _poseGate = new();
    private HeadPose _pose;
    private volatile bool _closed;
    private readonly List<SafeFileHandle> _watched = [];
    private int _logged;
    private float _nominalDt = 1f / 500;
    private long _rateStart, _rateCount;

    private double _imuRate;
    private bool _imuRunning;
    private float _temperature;

    public override int ProductId { get; }
    public override double ImuRate => _imuRate;
    public override bool ImuRunning => _imuRunning;
    public override float Temperature => _temperature;
    public override bool BiasReady => _fusion.BiasReady;
    public override Vector3 GyroBias => _fusion.GyroBias;
    private GyroCalibration _calibration;
    /// <summary>Калибровка на последнюю секунду.</summary>
    public GyroCalibration Calibration { get { lock (_poseGate) return _calibration; } }
    private Vector3 _magneticMin = new(float.MaxValue), _magneticMax = new(float.MinValue);
    /// <summary>Размах магнитометра с прошлого вопроса: по нему видно, отдаёт ли прошивка живые показания.</summary>
    public (Vector3 Min, Vector3 Max) TakeMagnetic()
    {
        lock (_poseGate)
        {
            var range = (_magneticMin, _magneticMax);
            (_magneticMin, _magneticMax) = (new(float.MaxValue), new(float.MinValue));
            return range;
        }
    }

    private GlassesDevice(SafeFileHandle handle, int productId, in GyroCalibration calibration)
    {
        _handle = handle;
        ProductId = productId;
        _fusion.Calibration = calibration;
        _stream = new FileStream(handle, FileAccess.ReadWrite, 0, true);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "VITURE HID", Priority = ThreadPriority.Highest };
        _reader.Start();
    }

    public override HeadPose Pose { get { lock (_poseGate) return _pose; } }

    public static GlassesDevice? TryOpen(GyroCalibration calibration)
    {
        foreach (var (path, pid) in EnumerateHid())
        {
            if (!VitureProtocol.IsBeast(pid)) continue;
            var handle = CreateFileW(path, 0xC0000000, 3, 0, 3, 0x40000000, 0);
            if (handle.IsInvalid) { Log.Warn($"HID {pid:X4} не открылся: код {Marshal.GetLastWin32Error()}."); handle.Dispose(); continue; }
            if (!IsControlInterface(handle)) { handle.Dispose(); continue; }
            Log.Info($"Очки VITURE Beast подключены (35CA:{pid:X4}).");
            var device = new GlassesDevice(handle, pid, calibration);
            device.WatchButtons();
            return device;
        }
        return null;
    }

    public override async Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800)
    {
        await _exchange.WaitAsync();
        try
        {
            if (_closed) return null;
            var tcs = new TaskCompletionSource<VitureFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            ushort reply = (ushort)(id + VitureProtocol.ReplyOffset);
            _waiting[reply] = tcs;
            try
            {
                var report = new byte[VitureProtocol.ReportSize + 1];
                VitureProtocol.Build(id, payload).CopyTo(report, 1);
                await _stream.WriteAsync(report);
                return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
            }
            catch (TimeoutException) { return null; }
            catch (IOException e) { Log.Warn($"HID 0x{id:X4}: {e.Message}"); return null; }
            catch (ObjectDisposedException) { return null; }
            finally { _waiting.TryRemove(reply, out _); }
        }
        finally { _exchange.Release(); }
    }

    /// <summary>Запускает поток IMU, снижая частоту, если прошивка отказала.</summary>
    public override async Task<bool> StartImuAsync(int rateCode)
    {
        for (int code = Math.Clamp(rateCode, 0, VitureProtocol.ImuRates.Length - 1); code >= 0; code--)
        {
            _nominalDt = 1f / VitureProtocol.ImuRates[code];
            var r = await RequestAsync(VitureProtocol.ImuControl, [2, (byte)code]);
            if (r is not { Status: 0 }) continue;
            _imuRunning = true;
            Log.Info($"IMU запущен: {VitureProtocol.ImuRates[code]} Гц.");
            return true;
        }
        Log.Error("Очки не запустили поток IMU.");
        return false;
    }

    public async Task StopImuAsync()
    {
        _imuRunning = false;
        await RequestAsync(VitureProtocol.ImuControl, [0, 0], 300);
    }

    public override void Recalibrate() => _fusion.Recalibrate();

    private void ReadLoop()
    {
        var buffer = new byte[VitureProtocol.ReportSize + 1];
        try
        {
            while (!_closed)
            {
                int n = _stream.Read(buffer, 0, buffer.Length);
                if (n < 1 + VitureProtocol.HeaderSize || !VitureProtocol.TryParse(buffer.AsSpan(1, n - 1), out var frame)) continue;
                if (VitureProtocol.TryParseImu(frame, out var sample)) OnSample(sample);
                else if (_waiting.TryGetValue(frame.MessageId, out var tcs)) tcs.TrySetResult(frame);
                else if (frame.MessageId >= 0x7000)
                {
                    if (_logged++ < 300) Log.Info($"Сообщение очков 0x{frame.MessageId:X4}: {Convert.ToHexString(frame.Payload)}");
                    OnReported(frame.MessageId, frame.Payload.Length > 0 ? frame.Payload[0] : 0);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (_closed) return;
            Log.Warn($"Связь с очками потеряна: {e.Message}");
            _closed = true;
            lock (_poseGate) _pose = default;
            OnDisconnected();
        }
    }

    /// <summary>
    /// Кнопки громкости очки дублируют отдельным устройством (Consumer Control). Пишем его отчёты в журнал:
    /// по ним видно, сообщает ли прошивка об отпускании кнопки.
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
                    for (int i = 0, n; i < 200 && !_closed && (n = stream.Read(buffer, 0, buffer.Length)) > 0; i++) Log.Info($"Кнопки 35CA:{pid:X4}: {Convert.ToHexString(buffer.AsSpan(0, n))}");
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException or ArgumentException) { }
            }) { IsBackground = true, Name = "Кнопки очков" }.Start();
        }
    }

    private void OnSample(in ImuSample sample)
    {
        _fusion.Update(sample, _nominalDt);
        _temperature = sample.TemperatureC;
        long now = Stopwatch.GetTimestamp();
        lock (_poseGate)
        {
            _pose = new HeadPose(_fusion.Orientation, _fusion.AngularVelocity, now, true);
            _magneticMin = Vector3.Min(_magneticMin, sample.Magnetic);
            _magneticMax = Vector3.Max(_magneticMax, sample.Magnetic);
        }
        _rateCount++;
        if (_rateStart == 0) _rateStart = now;
        double seconds = (now - _rateStart) / (double)Stopwatch.Frequency;
        if (seconds < 1) return;
        lock (_poseGate) _calibration = _fusion.Calibration;
        _imuRate = _rateCount / seconds;
        _rateCount = 0;
        _rateStart = now;
    }

    public override void Dispose()
    {
        if (!_closed && ImuRunning) StopImuAsync().Wait(500);
        _closed = true;
        CancelIoEx(_handle, 0);
        lock (_watched) foreach (var h in _watched) if (!h.IsClosed) CancelIoEx(h, 0);
        _stream.Dispose();
        _handle.Dispose();
        if (Thread.CurrentThread != _reader) _reader.Join(1000);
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
