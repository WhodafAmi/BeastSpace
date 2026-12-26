using System.Diagnostics;
using System.Runtime.InteropServices;
using BeastSpace.Bridge;
using BeastSpace.Core;

namespace BeastSpace.Platform;

public sealed class AudioRouter : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Thread _thread;
    public volatile float Gain;

    private readonly Action<string> _muted;
    /// <summary>Что сейчас со звуком, словами для пользователя.</summary>
    public volatile string Status = "";

    /// <param name="muted">Запоминает выключенное устройство; пусто — включено обратно.</param>
    public AudioRouter(AudioConfig config, BridgeClient? bridge, Action<string> muted)
    {
        _muted = muted;
        bool silence = config.Silence;
        var mode = config.Mode;
        var apps = config.Apps.ToArray();
        var output = config.Output;
        Gain = (float)(config.Volume / 100);
        _thread = new Thread(() => Run(mode, apps, output, silence, bridge)) { IsBackground = true, Name = "Звук", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public static List<ProcessEntry> Processes()
    {
        var result = new List<ProcessEntry>();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return result;
        var entry = new ProcessSnapshot { Size = (uint)Marshal.SizeOf<ProcessSnapshot>() };
        if (!Process32First(snapshot, ref entry)) return result;
        do
        {
            result.Add(new(entry.Id, entry.Parent, Path.GetFileNameWithoutExtension(entry.Name)));
        } while (Process32Next(snapshot, ref entry));
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessSnapshot
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    private static extern bool Process32First(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessSnapshot entry);
    [DllImport("kernel32", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessSnapshot entry);

    private void Run(AudioMode mode, string[] apps, string output, bool silence, BridgeClient? bridge)
    {
        var captures = new Dictionary<uint, Wasapi.Capture>();
        var mix = new AudioMix();
        var samples = new short[AudioMix.Chunk];
        Wasapi.Player? player = null;
        bool remote = output.Length == 0 && bridge is not null;
        string silenced = "";
        try
        {
            string usual = Wasapi.DefaultOutput();
            if (!remote)
            {
                string id = output.Length == 0 ? Wasapi.Glasses()?.Id ?? "" : output;
                if (id.Length == 0) { Status = "У очков нет звукового устройства на этом компьютере. Выберите наушники в списке."; return; }
                // Повтор в то же устройство дал бы эхо.
                if (id == usual) { Status = "Windows уже играет сюда весь звук: повторять его не нужно."; return; }
                player = new Wasapi.Player(id);
                Status = "Звук идёт в выбранные наушники.";
            }
            var next = DateTime.MinValue;
            var ready = new WaitHandle[] { _cancel.Token.WaitHandle };
            while (!_cancel.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= next)
                {
                    next = DateTime.UtcNow.AddSeconds(2);
                    List<uint> ids = mode == AudioMode.All ? [(uint)Environment.ProcessId] : AudioApps.Roots(Processes(), apps, (uint)Environment.ProcessId);
                    foreach (var id in captures.Keys.Except(ids).ToArray())
                    {
                        captures[id].Dispose(); captures.Remove(id); mix.Remove(id);
                    }
                    foreach (var id in ids.Except(captures.Keys).ToArray())
                    {
                        if (_cancel.IsCancellationRequested) break;
                        try { captures[id] = new Wasapi.Capture(id, mode == AudioMode.All); }
                        catch (Exception e) { Log.Warn($"Захват звука: {e.Message}"); }
                    }
                    ready = [_cancel.Token.WaitHandle, .. captures.Values.Take(60).Select(c => c.Ready)];
                    if (remote) Status = bridge!.State?.Audio is { Length: > 0 } there ? $"Звук идёт на компьютер с очками: {there}." : "Отправляю звук, но на компьютере с очками он пока не играет. Обновите там BeastSpace.";
                    // Здесь выключаем, только когда звук точно слышно там: иначе пользователь остался бы в тишине.
                    // На захват выключенное устройство не влияет: звук берётся раньше его громкости.
                    if (silence && mode == AudioMode.All && silenced.Length == 0 && usual.Length > 0 && (player is not null || bridge?.State?.Audio is { Length: > 0 }) && !Wasapi.IsMuted(usual))
                    {
                        Wasapi.Mute(usual, true);
                        _muted(silenced = usual);
                    }
                }
                foreach (var (id, capture) in captures) capture.Read(s => mix.Add(id, s));
                while (mix.Take(samples, Gain))
                {
                    if (remote)
                    {
                        if (!bridge!.Send(() => bridge.Link.Send(BridgeMessage.AudioFrame, MemoryMarshal.AsBytes(samples.AsSpan())))) return;
                    }
                    else player!.Play(samples, samples.Length);
                }
                // Буфер захвата — 20 мс: таймер Windows с шагом 15 мс давал бы пропуски, поэтому ждём сами порции.
                WaitHandle.WaitAny(ready, 10);
            }
        }
        catch (Exception e) { Status = $"Звук остановлен: {e.Message}"; Log.Warn(Status); }
        finally
        {
            if (silenced.Length > 0) Restore(silenced, _muted);
            foreach (var capture in captures.Values) capture.Dispose();
            player?.Dispose();
            if (remote) bridge!.Send(() => bridge.Link.Send(BridgeMessage.AudioStop, []));
        }
    }

    /// <summary>Возвращает звук устройству, которое выключила программа, — в том числе после её сбоя.</summary>
    public static void Restore(string device, Action<string> muted)
    {
        try { Wasapi.Mute(device, false); muted(""); }
        catch (Exception e) { Log.Warn($"Звук устройства не включился обратно: {e.Message}"); }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        if (_thread.Join(6000)) _cancel.Dispose();
    }
}
