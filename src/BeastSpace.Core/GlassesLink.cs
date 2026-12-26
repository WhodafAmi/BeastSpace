using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using BeastSpace.Core;

namespace BeastSpace.Platform;

/// <summary>Снимок состояния очков для интерфейса.</summary>
public sealed record GlassesState(string Firmware, int Brightness, int Volume, int Film, int DutyCycle, int Dof, int SideMode, int Size, int Distance, int VideoMode, bool? Worn);

public readonly record struct HeadPose(Quaternion Orientation, Vector3 AngularVelocity, long Ticks, bool Valid);

/// <summary>Очки, с которыми можно работать независимо от того, к какому компьютеру они подключены.</summary>
public abstract class GlassesLink : IDisposable
{
    private int _dofWarnings;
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

    /// <summary>Настройку поменяла сама программа по просьбе человека: команда и значение.</summary>
    public event Action<ushort, int>? Sent;

    public abstract Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800);
    /// <summary>Команда без ожидания ответа: возврат настройки не должен стоять в очереди за прошлым.</summary>
    public virtual Task PostAsync(ushort id, byte[] payload) => RequestAsync(id, payload);
    /// <summary>Кнопки очков заняты программой: система, к которой они подключены, не должна отзываться на них сама.</summary>
    public virtual Task HoldButtonsAsync(bool on) => Task.CompletedTask;
    public abstract Task<bool> StartImuAsync(int rateCode);
    public abstract void Recalibrate();
    /// <summary>Поправки, измеренные мастером калибровки. false — очки подключены к старой версии программы, которая их не знает.</summary>
    public abstract SensorAdjustment? Adjustment { get; }
    public abstract Task<bool> AdjustAsync(SensorAdjustment adjustment);
    public abstract void Dispose();

    /// <summary>−1, если очки не ответили или не знают такой настройки.</summary>
    public async Task<int> GetAsync(ushort id) => await RequestAsync(id, []) is { Status: 0 } r ? r.Value : -1;

    /// <summary>Возвращает false, только если очки явно отказали: часть команд они выполняют без ответа.</summary>
    public async Task<bool> SetAsync(ushort id, params byte[] payload)
    {
        if (payload.Length > 0) Sent?.Invoke(id, payload[0]);
        var r = await RequestAsync(id, payload);
        if (r is { Status: not 0 } bad) { Log.Warn($"Очки отклонили 0x{id:X4} [{string.Join(' ', payload)}]: код {bad.Status}."); return false; }
        return true;
    }

    /// <summary>
    /// Выключает встроенное слежение, если его включили кнопкой или сами очки: вместе с нашим оно двигало бы картинку дважды,
    /// и экраны ехали бы и крутились вслед за головой.
    /// </summary>
    public async Task<bool> HoldDofOffAsync()
    {
        if (await GetAsync(VitureProtocol.GetDof) <= 0) return false;
        await SetAsync(VitureProtocol.SetDof, 0);
        // Если очки не слушаются, журнал не должен заполниться одной строкой.
        if (_dofWarnings++ < 10) Log.Warn("Встроенный 3DoF очков был включён, выключаю: картинку держит программа.");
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

/// <summary>Обмен с Beast по USB HID: команды, датчики, калибровка. Как именно ходят отчёты, решает система.</summary>
public abstract class HidGlasses : GlassesLink
{
    private readonly Thread _reader;
    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<VitureFrame>> _waiting = new();
    private readonly SemaphoreSlim _exchange = new(1, 1), _write = new(1, 1);
    private readonly HeadFusion _fusion = new();
    private readonly Lock _poseGate = new();
    private HeadPose _pose;
    private volatile bool _closed;
    private int _logged;
    private float _nominalDt = 1f / 500;
    private long _rateStart, _rateCount;
    private double _imuRate;
    private bool _imuRunning;
    private long _imuAsked;
    private int _imuRateCode;
    private float _temperature;
    private Vector3 _magneticMin = new(float.MaxValue), _magneticMax = new(float.MinValue);
    private GyroCalibration _calibration;

    public override int ProductId { get; }
    public override double ImuRate => _imuRate;
    public override bool ImuRunning => _imuRunning;
    public override float Temperature => _temperature;
    public override bool BiasReady => _fusion.BiasReady;
    public override Vector3 GyroBias => _fusion.GyroBias;
    public override HeadPose Pose { get { lock (_poseGate) return _pose; } }
    /// <summary>Калибровка на последнюю секунду.</summary>
    public GyroCalibration Calibration { get { lock (_poseGate) return _calibration; } }
    public override SensorAdjustment? Adjustment => _fusion.Adjustment;
    protected bool Closed => _closed;

    protected HidGlasses(int productId, in GyroCalibration calibration, SensorAdjustment adjustment)
    {
        ProductId = productId;
        _fusion.Calibration = calibration;
        _fusion.Adjustment = adjustment;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "VITURE HID", Priority = ThreadPriority.Highest };
    }

    /// <summary>Начинает чтение; наследник вызывает, когда связь готова.</summary>
    protected void Start() => _reader.Start();

    /// <summary>Ждёт отчёт и кладёт его в начало буфера; возвращает длину. При обрыве бросает IOException.</summary>
    protected abstract int ReadReport(byte[] buffer);
    protected abstract Task WriteReportAsync(byte[] report);
    /// <summary>Прерывает чтение и освобождает устройство.</summary>
    protected abstract void CloseReports();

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
                await WriteAsync(id, payload);
                return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
            }
            catch (TimeoutException) { return null; }
            catch (IOException e) { Log.Warn($"HID 0x{id:X4}: {e.Message}"); return null; }
            catch (ObjectDisposedException) { return null; }
            finally { _waiting.TryRemove(reply, out _); }
        }
        finally { _exchange.Release(); }
    }

    private async Task WriteAsync(ushort id, byte[] payload)
    {
        await _write.WaitAsync();
        try { await WriteReportAsync(VitureProtocol.Build(id, payload)); }
        finally { _write.Release(); }
    }

    public override async Task PostAsync(ushort id, byte[] payload)
    {
        if (_closed) return;
        try { await WriteAsync(id, payload); }
        catch (IOException e) { Log.Warn($"HID 0x{id:X4}: {e.Message}"); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Запускает поток IMU, снижая частоту, если прошивка отказала.</summary>
    public override async Task<bool> StartImuAsync(int rateCode)
    {
        (_imuAsked, _imuRateCode) = (Stopwatch.GetTimestamp(), rateCode);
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

    /// <summary>Поток датчиков мог оборваться, например при смене видеорежима: без него экраны застыли бы перед глазами.</summary>
    public async Task ReviveImuAsync()
    {
        if (!_imuRunning || _closed || Stopwatch.GetElapsedTime(Math.Max(Pose.Ticks, _imuAsked)).TotalSeconds < 5) return;
        Log.Warn("Датчики очков замолчали, запускаю заново.");
        await StartImuAsync(_imuRateCode);
    }

    public async Task StopImuAsync()
    {
        _imuRunning = false;
        await RequestAsync(VitureProtocol.ImuControl, [0, 0], 300);
    }

    public override void Recalibrate() => _fusion.Recalibrate();
    public event Action? Adjusted;
    public override Task<bool> AdjustAsync(SensorAdjustment adjustment)
    {
        _fusion.Adjustment = adjustment.Normalized();
        Log.Info($"Поправки датчика: масштаб поворота {_fusion.Adjustment.YawScale:F4}, наклон горизонта {_fusion.Adjustment.RollDeg:F2}°.");
        Adjusted?.Invoke();
        return Task.FromResult(true);
    }

    private void ReadLoop()
    {
        var buffer = new byte[VitureProtocol.ReportSize];
        try
        {
            while (!_closed)
            {
                int n = ReadReport(buffer);
                if (n < VitureProtocol.HeaderSize || !VitureProtocol.TryParse(buffer.AsSpan(0, n), out var frame)) continue;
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

    private void OnSample(in ImuSample sample)
    {
        _fusion.Update(sample, _nominalDt);
        _temperature = sample.TemperatureC;
        long now = Stopwatch.GetTimestamp();
        lock (_poseGate)
        {
            _pose = new HeadPose(_fusion.HeadOrientation, _fusion.HeadVelocity, now, true);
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
        CloseReports();
        if (_reader.IsAlive && Thread.CurrentThread != _reader) _reader.Join(1000);
    }
}
