using System.Runtime.InteropServices;
using BeastSpace.Platform;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace BeastSpace.Bridge;

/// <summary>Перевод кадров между BGRA и NV12 на видеокарте.</summary>
internal sealed class ColorConverter : IDisposable
{
    private readonly ID3D11VideoDevice _device;
    private readonly ID3D11VideoContext1 _context;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly ID3D11VideoProcessor _processor;
    private readonly RawRect _rect;

    public ColorConverter(ID3D11Device device, ID3D11DeviceContext context, int width, int height, int hz, bool toVideo)
    {
        _device = device.QueryInterface<ID3D11VideoDevice>();
        _context = context.QueryInterface<ID3D11VideoContext1>();
        _enumerator = _device.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive, InputFrameRate = new Rational((uint)hz, 1), OutputFrameRate = new Rational((uint)hz, 1),
            InputWidth = (uint)width, InputHeight = (uint)height, OutputWidth = (uint)width, OutputHeight = (uint)height, Usage = VideoUsage.OptimalSpeed,
        });
        _processor = _device.CreateVideoProcessor(_enumerator, 0);
        _rect = new RawRect(0, 0, width, height);
        var (from, to) = (ColorSpaceType.RgbFullG22NoneP709, ColorSpaceType.YcbcrStudioG22LeftP709);
        if (!toVideo) (from, to) = (to, from);
        _context.VideoProcessorSetStreamColorSpace1(_processor, 0, from);
        _context.VideoProcessorSetOutputColorSpace1(_processor, to);
        // «Улучшайзеры» драйвера искажают текст и добавляют задержку.
        _context.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _context.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
    }

    public ID3D11VideoProcessorOutputView OutputView(ID3D11Texture2D texture) => _device.CreateVideoProcessorOutputView(texture, _enumerator,
        new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });

    public void Convert(ID3D11Texture2D source, uint slice, ID3D11VideoProcessorOutputView target)
    {
        using var input = _device.CreateVideoProcessorInputView(source, _enumerator, new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D, Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = slice },
        });
        _context.VideoProcessorSetStreamSourceRect(_processor, 0, true, _rect);
        _context.VideoProcessorBlt(_processor, target, 0, 1, [new VideoProcessorStream { Enable = true, InputSurface = input }]).CheckError();
    }

    public void Dispose() { _processor.Dispose(); _enumerator.Dispose(); _context.Dispose(); _device.Dispose(); }
}

internal static class Media
{
    public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly RegisterTypeInfo H264 = new() { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
    public const int NeedMoreInput = unchecked((int)0xC00D6D72), StreamChange = unchecked((int)0xC00D6D61);

    static Media() => MediaFactory.MFStartup(true).CheckError();

    /// <summary>Собственная ссылка на элемент списка: сам список при освобождении обнуляет свои.</summary>
    public static IMFActivate Own(IMFActivate item)
    {
        item.AddRef();
        return new IMFActivate(item.NativePointer);
    }

    public static IMFDXGIDeviceManager Manager(ID3D11Device device)
    {
        var manager = MediaFactory.MFCreateDXGIDeviceManager();
        manager.ResetDevice(device).CheckError();
        return manager;
    }

    public static IMFMediaType VideoType(Guid format, int width, int height, int hz)
    {
        var t = MediaFactory.MFCreateMediaType();
        t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        t.Set(MediaTypeAttributeKeys.Subtype, format);
        t.Set(MediaTypeAttributeKeys.FrameSize, (ulong)(uint)width << 32 | (uint)height);
        t.Set(MediaTypeAttributeKeys.FrameRate, (ulong)(uint)hz << 32 | 1);
        t.Set(MediaTypeAttributeKeys.PixelAspectRatio, 1UL << 32 | 1);
        t.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        return t;
    }
}

/// <summary>Настройки кодека, которых нет в типах Media Foundation.</summary>
[ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICodecApi
{
    [PreserveSig] int IsSupported(in Guid api);
    [PreserveSig] int IsModifiable(in Guid api);
    [PreserveSig] int GetParameterRange(in Guid api, nint min, nint max, nint step);
    [PreserveSig] int GetParameterValues(in Guid api, nint values, nint count);
    [PreserveSig] int GetDefaultValue(in Guid api, nint value);
    [PreserveSig] int GetValue(in Guid api, nint value);
    [PreserveSig] int SetValue(in Guid api, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
}

/// <summary>Аппаратное сжатие H.264 с минимальной задержкой. Готовые кадры приходят в отдельном потоке.</summary>
public sealed class VideoEncoder : IDisposable
{
    public delegate void EncodedHandler(int tag, ReadOnlySpan<byte> data);

    private readonly ID3D11DeviceContext _context;
    private readonly IMFDXGIDeviceManager _manager;
    private readonly IMFActivate _activate;
    private readonly IMFTransform _transform;
    private readonly ColorConverter _converter;
    private readonly (ID3D11Texture2D Texture, ID3D11VideoProcessorOutputView View)[] _pool;
    private readonly EncodedHandler _output;
    private readonly Thread _events;
    private readonly int _hz;
    private int _next, _credits;
    private volatile bool _stop;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name { get; }
    /// <summary>Кодировщик освободился и готов взять кадр.</summary>
    public event Action? CanSubmit;
    public event Action<Exception>? Failed;

    public VideoEncoder(ID3D11Device device, ID3D11DeviceContext context, int width, int height, int hz, int bitrateMbps, EncodedHandler output)
    {
        _context = context;
        _output = output;
        _hz = hz;
        _manager = Media.Manager(device);
        (_activate, _transform, Name) = Open(width, height, hz, bitrateMbps);
        _converter = new ColorConverter(device, context, width, height, hz, toVideo: true);
        _pool = new (ID3D11Texture2D, ID3D11VideoProcessorOutputView)[8];
        for (int i = 0; i < _pool.Length; i++)
        {
            var t = device.CreateTexture2D(new Texture2DDescription(Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
            _pool[i] = (t, _converter.OutputView(t));
        }
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        _events = new Thread(EventLoop) { IsBackground = true, Name = "Сжатие видео", Priority = ThreadPriority.AboveNormal };
        _events.Start();
    }

    private (IMFActivate, IMFTransform, string) Open(int width, int height, int hz, int mbps)
    {
        var errors = new List<string>();
        using var all = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter), null, Media.H264);
        foreach (var activate in all)
        {
            string name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
            IMFTransform? t = null;
            try
            {
                t = activate.ActivateObject<IMFTransform>();
                t.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                // Кодировщик чужой видеокарты отказывается здесь.
                t.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_manager.NativePointer);
                Configure(t, mbps, hz);
                using var output = Media.VideoType(VideoFormatGuids.H264, width, height, hz);
                output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)mbps * 1_000_000);
                output.Set(MediaTypeAttributeKeys.Mpeg2Profile, 100u);
                t.SetOutputType(0, output, 0);
                using var input = Media.VideoType(VideoFormatGuids.NV12, width, height, hz);
                t.SetInputType(0, input, 0);
                return (Media.Own(activate), t, name);
            }
            catch (Exception e) when (e is SharpGenException or COMException)
            {
                errors.Add($"{name}: {e.Message.Trim()}");
                t?.Dispose();
                activate.ShutdownObject();
            }
        }
        _manager.Dispose();
        throw new InvalidOperationException($"Видеокарта не умеет сжимать H.264 {width}×{height}@{hz}. {string.Join("; ", errors)}");
    }

    private static void Configure(IMFTransform t, int mbps, int hz)
    {
        object com = Marshal.GetObjectForIUnknown(t.NativePointer);
        try
        {
            if (com is not ICodecApi api) return;
            void Set(string id, object value)
            {
                var guid = new Guid(id);
                if (api.IsSupported(guid) != 0) return;
                int r = api.SetValue(guid, ref value);
                if (r < 0) Log.Warn($"Кодировщик не принял настройку {id}: 0x{r:X8}.");
            }
            Set("1c0608e9-370c-4710-8a58-cb6181c42423", 0u); // постоянный битрейт
            Set("f7222374-2144-4815-b550-a37f8e12ee52", (uint)mbps * 1_000_000);
            Set("9c27891a-ed7a-40e1-88e8-b22727a024ee", true); // низкая задержка
            Set("8d390aac-dc5c-4200-b57f-814d04babab2", 0u); // без B-кадров
            // Потерь в канале нет, поэтому тяжёлые опорные кадры почти не нужны.
            Set("95f31b26-95a4-41aa-9303-246a7fc6eef1", (uint)hz * 10);
        }
        finally { Marshal.ReleaseComObject(com); }
    }

    public bool Ready => Volatile.Read(ref _credits) > 0;

    public void Submit(ID3D11Texture2D bgra, int tag)
    {
        Interlocked.Decrement(ref _credits);
        var (texture, view) = _pool[_next];
        _next = (_next + 1) % _pool.Length;
        _converter.Convert(bgra, 0, view);
        using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
        buffer.CurrentLength = buffer.MaxLength;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = tag * (10_000_000L / _hz);
        sample.SampleDuration = 10_000_000L / _hz;
        _transform.ProcessInput(0, sample, 0);
        _context.Flush();
    }

    private void EventLoop()
    {
        try
        {
            using var events = _transform.QueryInterface<IMFMediaEventGenerator>();
            while (!_stop)
            {
                using var e = events.GetEvent(0);
                if (e.EventType == MediaEventTypes.TransformDrainComplete) { _drained.TrySetResult(); return; }
                if (e.EventType == MediaEventTypes.TransformNeedInput) { Interlocked.Increment(ref _credits); CanSubmit?.Invoke(); }
                else if (e.EventType == MediaEventTypes.TransformHaveOutput) Drain();
            }
        }
        catch (Exception e)
        {
            if (!_stop) Failed?.Invoke(e);
        }
    }

    private unsafe void Drain()
    {
        var data = new OutputDataBuffer();
        var r = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
        if (r.Code == Media.StreamChange)
        {
            using var type = _transform.GetOutputAvailableType(0, 0);
            _transform.SetOutputType(0, type, 0);
            return;
        }
        r.CheckError();
        using var sample = data.Sample;
        data.Events?.Dispose();
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out nint pointer, out _, out int length);
        try { _output((int)Math.Round(sample.SampleTime / (10_000_000.0 / _hz)), new ReadOnlySpan<byte>((void*)pointer, length)); }
        finally { buffer.Unlock(); }
    }

    public void Dispose()
    {
        // Дождаться последнего кадра до ShutdownObject: у MFT остаются фоновые задачи.
        try
        {
            _transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
            _transform.ProcessMessage(TMessageType.MessageCommandDrain, 0);
            if (!_drained.Task.Wait(1200)) _transform.ProcessMessage(TMessageType.MessageCommandFlush, 0);
            _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
        }
        catch (Exception e) { Log.Warn($"Остановка кодировщика: {e.GetType().Name}"); }
        _stop = true;
        // Прерывает ожидание события в потоке кодировщика.
        _activate.ShutdownObject();
        _events.Join(4000);
        _transform.Dispose();
        _activate.Dispose();
        foreach (var (texture, view) in _pool) { view.Dispose(); texture.Dispose(); }
        _converter.Dispose();
        _manager.Dispose();
    }
}

/// <summary>Аппаратная распаковка H.264. Все методы вызываются из одного потока.</summary>
public sealed class VideoDecoder : IDisposable
{
    private readonly IMFDXGIDeviceManager _manager;
    private readonly IMFActivate _activate;
    private readonly IMFTransform _transform;
    private readonly int _hz;

    public VideoDecoder(ID3D11Device device, int width, int height, int hz)
    {
        _hz = hz;
        _manager = Media.Manager(device);
        using var all = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter), Media.H264, null);
        _activate = Media.Own(all.FirstOrDefault() ?? throw new InvalidOperationException("В Windows нет декодера H.264."));
        _transform = _activate.ActivateObject<IMFTransform>();
        _transform.Attributes.Set(Media.LowLatency, 1u);
        _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_manager.NativePointer);
        using var input = Media.VideoType(VideoFormatGuids.H264, width, height, hz);
        _transform.SetInputType(0, input, 0);
        PickOutput();
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
    }

    private void PickOutput()
    {
        for (int i = 0; ; i++)
        {
            using var type = _transform.GetOutputAvailableType(0, i);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
            _transform.SetOutputType(0, type, 0);
            return;
        }
    }

    public unsafe void Decode(int tag, ReadOnlySpan<byte> data, Action<int, ID3D11Texture2D, uint> output)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(data.Length);
        buffer.Lock(out nint pointer, out _, out _);
        data.CopyTo(new Span<byte>((void*)pointer, data.Length));
        buffer.Unlock();
        buffer.CurrentLength = data.Length;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = tag * (10_000_000L / _hz);
        _transform.ProcessInput(0, sample, 0);
        while (true)
        {
            var result = new OutputDataBuffer();
            var r = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref result, out _);
            result.Events?.Dispose();
            if (r.Code == Media.NeedMoreInput) return;
            if (r.Code == Media.StreamChange) { PickOutput(); continue; }
            r.CheckError();
            using var decoded = result.Sample;
            using var first = decoded.GetBufferByIndex(0);
            using var dxgi = first.QueryInterfaceOrNull<IMFDXGIBuffer>() ?? throw new InvalidOperationException("Видеокарта не умеет распаковывать H.264 этого размера.");
            using var texture = new ID3D11Texture2D(dxgi.GetResource(typeof(ID3D11Texture2D).GUID));
            output((int)Math.Round(decoded.SampleTime / (10_000_000.0 / _hz)), texture, dxgi.SubresourceIndex);
        }
    }

    public void Dispose()
    {
        _transform.Dispose();
        _activate.ShutdownObject();
        _activate.Dispose();
        _manager.Dispose();
    }
}
