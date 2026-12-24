using System.Runtime.InteropServices;
using BeastSpace.Core;

namespace BeastSpace.Platform;

/// <summary>
/// Звук Windows без сторонних библиотек: список устройств, захват звука процессов и вывод. Объекты захвата и вывода
/// живут в фоновых потоках, где их и создали.
/// </summary>
public static class Wasapi
{
    public sealed record Device(string Id, string Name);

    private const int Render = 0, Console = 0, ActiveState = 1, AllContexts = 23;
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    public static IReadOnlyList<Device> Outputs()
    {
        var list = new List<Device>();
        Enumerator().EnumAudioEndpoints(Render, ActiveState, out var all);
        all.GetCount(out int count);
        for (int i = 0; i < count; i++)
        {
            all.Item(i, out var d);
            d.GetId(out var id);
            list.Add(new(id, NameOf(d)));
        }
        return list;
    }

    public static string DefaultOutput()
    {
        if (Enumerator().GetDefaultAudioEndpoint(Render, Console, out var d) != 0) return "";
        d.GetId(out var id);
        return id;
    }

    /// <summary>Наушники самих очков, если они подключены к этому компьютеру.</summary>
    public static Device? Glasses() => Outputs().FirstOrDefault(d => d.Name.Contains("VITURE", StringComparison.OrdinalIgnoreCase) || d.Name.Contains("Beast", StringComparison.OrdinalIgnoreCase));

    public static bool IsMuted(string device)
    {
        Volume(device).GetMute(out bool muted);
        return muted;
    }

    public static void Mute(string device, bool mute)
    {
        var none = Guid.Empty;
        Volume(device).SetMute(mute, ref none);
    }

    /// <summary>Номера процессов, у которых сейчас открыт звук.</summary>
    public static IReadOnlyList<uint> SoundingProcesses()
    {
        var ids = new HashSet<uint>();
        foreach (var session in Sessions())
            if (session.GetProcessId(out uint id) == 0 && id != 0) ids.Add(id);
        return [.. ids];
    }

    /// <summary>Громкость программы в микшере Windows.</summary>
    internal static void MuteProcess(uint process, bool mute)
    {
        var none = Guid.Empty;
        foreach (var session in Sessions())
            if (session.GetProcessId(out uint id) == 0 && id == process) ((ISimpleAudioVolume)session).SetMute(mute, ref none);
    }

    private static IEnumerable<IAudioSessionControl2> Sessions()
    {
        Enumerator().EnumAudioEndpoints(Render, ActiveState, out var all);
        all.GetCount(out int count);
        for (int i = 0; i < count; i++)
        {
            all.Item(i, out var device);
            var iid = typeof(IAudioSessionManager2).GUID;
            device.Activate(ref iid, AllContexts, 0, out var manager);
            ((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions);
            sessions.GetCount(out int n);
            for (int k = 0; k < n; k++)
            {
                sessions.GetSession(k, out var session);
                yield return session;
            }
        }
    }

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;

    private static IMMDevice Open(string id)
    {
        Marshal.ThrowExceptionForHR(Enumerator().GetDevice(id, out var device));
        return device;
    }

    private static IAudioEndpointVolume Volume(string device)
    {
        var iid = typeof(IAudioEndpointVolume).GUID;
        Open(device).Activate(ref iid, AllContexts, 0, out var volume);
        return (IAudioEndpointVolume)volume;
    }

    private static string NameOf(IMMDevice device)
    {
        device.OpenPropertyStore(0, out var store);
        var key = new PropertyKey { Set = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        store.GetValue(ref key, out var value);
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
        finally { PropVariantClear(ref value); }
    }

    private static nint Format()
    {
        var format = new WaveFormat
        {
            Tag = 1, Channels = AudioMix.Channels, Rate = AudioMix.Rate, Bits = 16,
            Align = AudioMix.Channels * 2, BytesPerSecond = AudioMix.Rate * AudioMix.Channels * 2,
        };
        nint memory = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormat>());
        Marshal.StructureToPtr(format, memory, false);
        return memory;
    }

    private const uint Loopback = 0x00020000, EventCallback = 0x00040000, Convert = 0x80000000, ConvertWell = 0x08000000;

    /// <summary>Захват звука дерева одного процесса или, наоборот, всего звука кроме него.</summary>
    public sealed class Capture : IDisposable
    {
        private readonly IAudioClient _client;
        private readonly IAudioCaptureClient _capture;
        private readonly AutoResetEvent _event = new(false);
        /// <summary>Параметры захвата: Windows читает их и после включения, поэтому память живёт вместе с захватом.</summary>
        private readonly nint _parameters;
        private short[] _buffer = new short[AudioMix.Chunk * 4];

        public Capture(uint process, bool everythingElse)
        {
            _parameters = Marshal.AllocHGlobal(64);
            nint format = Format();
            try
            {
                // Включать захват надо прямо в ответе Windows и с буфером в 20 мс — иначе «разрушительный сбой».
                _client = ActivateLoopback(_parameters, process, everythingElse, c => c.Initialize(0, Loopback | EventCallback, 200_000, 0, format, 0));
            }
            finally { Marshal.FreeHGlobal(format); }
            Marshal.ThrowExceptionForHR(_client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(_client.GetService(ref iid, out var service));
            _capture = (IAudioCaptureClient)service;
            Marshal.ThrowExceptionForHR(_client.Start());
        }

        /// <summary>Срабатывает, когда набралась очередная порция. Буфер мал: ждать надо по нему, а не по таймеру.</summary>
        public WaitHandle Ready => _event;

        /// <summary>Отдаёт всё накопившееся.</summary>
        public void Read(Action<ReadOnlySpan<short>> take)
        {
            while (true)
            {
                Marshal.ThrowExceptionForHR(_capture.GetNextPacketSize(out uint size));
                if (size == 0) return;
                Marshal.ThrowExceptionForHR(_capture.GetBuffer(out nint data, out uint frames, out int flags, out _, out _));
                int samples = (int)frames * AudioMix.Channels;
                if (_buffer.Length < samples) _buffer = new short[samples];
                // Флаг 2 — тишина: в буфере при этом может лежать что угодно.
                if ((flags & 2) != 0) Array.Clear(_buffer, 0, samples);
                else Marshal.Copy(data, _buffer, 0, samples);
                _capture.ReleaseBuffer(frames);
                take(_buffer.AsSpan(0, samples));
            }
        }

        public void Dispose()
        {
            _client.Stop();
            Marshal.FinalReleaseComObject(_capture);
            Marshal.FinalReleaseComObject(_client);
            Marshal.FreeHGlobal(_parameters);
            _event.Dispose();
        }
    }

    /// <summary>Вывод на устройство. Задержка держится около 30–80 мс: лишнее отбрасывается, а не копится.</summary>
    public sealed class Player : IDisposable
    {
        private readonly IAudioClient _client;
        private readonly IAudioRenderClient _render;
        private readonly uint _size;
        private const int Cushion = AudioMix.Rate / 50, Limit = AudioMix.Rate / 10;

        public Player(string device)
        {
            var iid = AudioClientId;
            Marshal.ThrowExceptionForHR(Open(device).Activate(ref iid, AllContexts, 0, out var client));
            _client = (IAudioClient)client;
            nint format = Format();
            try { Marshal.ThrowExceptionForHR(_client.Initialize(0, Convert | ConvertWell, 2_000_000, 0, format, 0)); }
            finally { Marshal.FreeHGlobal(format); }
            Marshal.ThrowExceptionForHR(_client.GetBufferSize(out _size));
            var service = typeof(IAudioRenderClient).GUID;
            Marshal.ThrowExceptionForHR(_client.GetService(ref service, out var render));
            _render = (IAudioRenderClient)render;
            Marshal.ThrowExceptionForHR(_client.Start());
        }

        public void Play(short[] samples, int count)
        {
            Marshal.ThrowExceptionForHR(_client.GetCurrentPadding(out uint queued));
            if (queued > Limit) return;
            // Пустой буфер после паузы: сначала подушка тишины, иначе каждая заминка сети щёлкала бы.
            if (queued == 0) Put(null, Cushion);
            Put(samples, count / AudioMix.Channels);
        }

        private void Put(short[]? samples, int frames)
        {
            Marshal.ThrowExceptionForHR(_client.GetCurrentPadding(out uint queued));
            frames = Math.Min(frames, (int)(_size - queued));
            if (frames <= 0) return;
            Marshal.ThrowExceptionForHR(_render.GetBuffer((uint)frames, out nint data));
            if (samples is not null) Marshal.Copy(samples, 0, data, frames * AudioMix.Channels);
            _render.ReleaseBuffer((uint)frames, samples is null ? 2 : 0);
        }

        public void Dispose()
        {
            _client.Stop();
            Marshal.FinalReleaseComObject(_client);
        }
    }

    private static IAudioClient ActivateLoopback(nint memory, uint process, bool everythingElse, Func<IAudioClient, int> start)
    {
        // Сначала PROPVARIANT, за ним сами параметры.
        nint blob = memory + Marshal.SizeOf<PropVariant>();
        Marshal.StructureToPtr(new LoopbackParameters { Type = 1, Process = process, Mode = everythingElse ? 1 : 0 }, blob, false);
        Marshal.StructureToPtr(new PropVariant { Type = 65, Size = (uint)Marshal.SizeOf<LoopbackParameters>(), Data = blob }, memory, false);
        var handler = new Completion(start);
        var iid = AudioClientId;
        ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, memory, handler, out var operation);
        if (!handler.Done.Wait(5000)) throw new InvalidOperationException("Windows не ответила на запрос захвата звука.");
        // Запрос держит захват, пока его самого не отпустить, а второй захват того же процесса Windows не даст.
        Marshal.FinalReleaseComObject(operation);
        Marshal.ThrowExceptionForHR(handler.Result);
        return handler.Client!;
    }

    private sealed class Completion(Func<IAudioClient, int> start) : IActivateCompletion, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public int Result;
        public IAudioClient? Client;

        public void ActivateCompleted(IActivateOperation operation)
        {
            try
            {
                operation.GetActivateResult(out Result, out var client);
                if (Result == 0) Result = start(Client = (IAudioClient)client);
            }
            catch (Exception e) { Result = e.HResult; }
            Done.Set();
        }
    }

    // ───────────── Windows ─────────────

    [StructLayout(LayoutKind.Sequential)] private struct LoopbackParameters { public int Type; public uint Process; public int Mode; }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] private struct WaveFormat { public short Tag, Channels; public int Rate, BytesPerSecond; public short Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Set; public int Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
        [FieldOffset(8)] public uint Size;
        [FieldOffset(16)] public nint Data;
    }

    [DllImport("ole32")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("mmdevapi", PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid iid, nint parameters, IActivateCompletion handler, out IActivateOperation operation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateCompletion { void ActivateCompleted(IActivateOperation operation); }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateOperation { void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object client); }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int state, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int share, uint flags, long duration, long period, nint format, nint session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int share, nint format, nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out int flags, out ulong position, out ulong time);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out nint data);
        [PreserveSig] int ReleaseBuffer(uint frames, int flags);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar();
        void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar();
        void SetChannelVolumeLevel();
        void SetChannelVolumeLevelScalar();
        void GetChannelVolumeLevel();
        void GetChannelVolumeLevelScalar();
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        void GetState();
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint id);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
