using System.Runtime.InteropServices;
using Android.Hardware.Usb;
using BeastSpace.Core;
using BeastSpace.Platform;
using Java.Nio;

namespace BeastSpace.Droid;

/// <summary>Beast по USB. Android отдаёт устройство целиком, поэтому управляющий интерфейс находим и занимаем сами.</summary>
public sealed class UsbGlasses : HidGlasses
{
    private const int Queue = 6;
    private readonly UsbDeviceConnection _connection;
    private readonly UsbInterface _face;
    private readonly UsbEndpoint? _out;
    private readonly (UsbRequest Request, ByteBuffer Buffer, nint Address)[] _reads;
    private readonly Lock _use = new();
    private bool _released;
    private UsbSilence _silence;
    private int _empty;

    public string DeviceName { get; }

    public static UsbDevice? Find(UsbManager usb) => usb.DeviceList?.Values.FirstOrDefault(d => d.VendorId == VitureProtocol.VendorId && VitureProtocol.IsBeast(d.ProductId));

    /// <summary>Разрешение на устройство к этому времени уже получено.</summary>
    public static UsbGlasses? TryOpen(UsbManager usb, UsbDevice device, in GyroCalibration calibration, SensorAdjustment adjustment)
    {
        var connection = usb.OpenDevice(device);
        if (connection is null) { Log.Warn("Очки не открылись по USB."); return null; }
        // У очков несколько HID-интерфейсов: наш отвечает описанием со страницей FF00. Сначала пробуем похожие на него.
        var faces = Enumerable.Range(0, device.InterfaceCount).Select(device.GetInterface).Where(f => f.InterfaceClass == UsbClass.Hid && In(f) is not null)
            .OrderByDescending(f => Out(f) is not null).ThenByDescending(f => In(f)!.MaxPacketSize).ThenByDescending(f => f.Id);
        foreach (var face in faces)
        {
            if (!connection.ClaimInterface(face, true)) continue;
            if (IsControl(connection, face))
            {
                try { return new UsbGlasses(device, connection, face, calibration, adjustment); }
                catch (IOException e) { Log.Warn($"Очки: {e.Message}"); connection.Close(); return null; }
            }
            connection.ReleaseInterface(face);
        }
        connection.Close();
        Log.Warn($"У очков нет управляющего интерфейса: {string.Join(", ", Enumerable.Range(0, device.InterfaceCount).Select(device.GetInterface).Select(f => $"{f.Id}:{f.InterfaceClass}/{f.EndpointCount}"))}.");
        return null;
    }

    private static UsbEndpoint? In(UsbInterface f) => Endpoint(f, UsbAddressing.In);
    private static UsbEndpoint? Out(UsbInterface f) => Endpoint(f, UsbAddressing.Out);
    private static UsbEndpoint? Endpoint(UsbInterface f, UsbAddressing way) => Enumerable.Range(0, f.EndpointCount).Select(f.GetEndpoint).FirstOrDefault(e => e!.Type == UsbAddressing.XferInterrupt && e.Direction == way);

    private static bool IsControl(UsbDeviceConnection connection, UsbInterface face)
    {
        var descriptor = new byte[256];
        // GET_DESCRIPTOR (Report) к интерфейсу.
        int n = connection.ControlTransfer((UsbAddressing)0x81, 6, 0x2200, face.Id, descriptor, descriptor.Length, 500);
        return n >= 3 && descriptor is [0x06, 0x00, 0xFF, ..];
    }

    private UsbGlasses(UsbDevice device, UsbDeviceConnection connection, UsbInterface face, in GyroCalibration calibration, SensorAdjustment adjustment) : base(device.ProductId, calibration, adjustment)
    {
        DeviceName = device.DeviceName;
        (_connection, _face, _out) = (connection, face, Out(face));
        _reads = new (UsbRequest, ByteBuffer, nint)[Queue];
        // Несколько запросов в очереди: при 500 отсчётах в секунду ни один не потеряется, пока разбирается предыдущий.
        for (int i = 0; i < Queue; i++)
        {
            var buffer = ByteBuffer.AllocateDirect(VitureProtocol.ReportSize)!;
            var request = new UsbRequest();
            if (!request.Initialize(connection, In(face)) || !request.Queue(buffer)) throw new IOException("Очередь USB не открылась.");
            _reads[i] = (request, buffer, buffer.GetDirectBufferAddress());
        }
        Log.Info($"Очки 35CA:{device.ProductId:X4} открыты по USB: интерфейс {face.Id}, запись {(_out is null ? "через управляющий канал" : "напрямую")}.");
        Start();
    }

    protected override int ReadReport(byte[] into)
    {
        while (true)
        {
            lock (_use)
            {
                if (_released || Closed) throw new IOException("USB закрыт.");
                UsbRequest? done;
                long asked = System.Diagnostics.Stopwatch.GetTimestamp();
                try { done = _connection.RequestWait(200); }
                catch (Java.Util.Concurrent.TimeoutException) { continue; }
                if (done is null)
                {
                    var waited = System.Diagnostics.Stopwatch.GetElapsedTime(asked);
                    if (_silence.Failed(waited)) throw new IOException("Очки отключены.");
                    if (_empty++ < 10) Log.Info($"USB очков: пустой ответ через {waited.TotalMilliseconds:F0} мс, жду дальше.");
                    Thread.Sleep(10);
                    continue;
                }
                _silence.Heard();
                foreach (var (request, buffer, address) in _reads)
                {
                    if (!done.Equals(request)) continue;
                    int n = Math.Min(buffer.Position(), into.Length);
                    Marshal.Copy(address, into, 0, n);
                    buffer.Clear();
                    if (!request.Queue(buffer)) throw new IOException("Очки отключены.");
                    return n;
                }
            }
        }
    }

    protected override Task WriteReportAsync(byte[] report) => Task.Run(() =>
    {
        if (_released) throw new IOException("USB закрыт.");
        int sent = _out is not null ? _connection.BulkTransfer(_out, report, report.Length, 500)
            : _connection.ControlTransfer((UsbAddressing)0x21, 9, 0x0200, _face.Id, report, report.Length, 500);
        if (sent != report.Length) throw new IOException("Очки не приняли команду.");
    });

    protected override void CloseReports()
    {
        lock (_use)
        {
            if (_released) return;
            _released = true;
            foreach (var (request, _, _) in _reads) { request.Cancel(); request.Close(); }
            _connection.ReleaseInterface(_face);
            _connection.Close();
        }
    }
}
