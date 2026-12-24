using System.Diagnostics;
using System.Runtime.InteropServices;
using BeastSpace.Bridge;
using BeastSpace.Core;

namespace BeastSpace.Platform;

public sealed class AudioRouter : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Thread _thread;

    public AudioRouter(AudioConfig config, BridgeClient? bridge)
    {
        var mode = config.Mode;
        var apps = config.Apps.ToArray();
        var output = config.Output;
        var volume = (float)(config.Volume / 100);
        _thread = new Thread(() => Run(mode, apps, output, volume, bridge)) { IsBackground = true };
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

    private void Run(AudioMode mode, string[] apps, string output, float volume, BridgeClient? bridge)
    {
        var captures = new Dictionary<uint, Wasapi.Capture>();
        var mix = new AudioMix();
        var samples = new short[AudioMix.Chunk];
        Wasapi.Player? player = null;
        bool remote = output.Length == 0 && bridge is not null;
        try
        {
            if (!remote)
            {
                string id = output.Length == 0 ? Wasapi.Glasses()?.Id ?? "" : output;
                if (id.Length == 0) throw new InvalidOperationException("VITURE audio output unavailable");
                player = new Wasapi.Player(id);
            }
            var next = DateTime.MinValue;
            while (!_cancel.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= next)
                {
                    next = DateTime.UtcNow.AddSeconds(2);
                    var ids = mode == AudioMode.All ? [(uint)Environment.ProcessId] : AudioApps.Roots(Processes(), apps, (uint)Environment.ProcessId);
                    foreach (var id in captures.Keys.Except(ids).ToArray())
                    {
                        captures[id].Dispose(); captures.Remove(id); mix.Remove(id);
                    }
                    foreach (var id in ids.Except(captures.Keys))
                    {
                        if (_cancel.IsCancellationRequested) break;
                        try { captures[id] = new Wasapi.Capture(id, mode == AudioMode.All); }
                        catch (Exception e) { Log.Warn($"Audio capture: {e.Message}"); }
                    }
                }
                foreach (var (id, capture) in captures) capture.Read(s => mix.Add(id, s));
                while (mix.Take(samples, volume))
                {
                    if (remote)
                    {
                        if (!bridge!.Send(() => bridge.Link.Send(BridgeMessage.AudioFrame, MemoryMarshal.AsBytes(samples.AsSpan())))) return;
                    }
                    else player!.Play(samples, samples.Length);
                }
                _cancel.Token.WaitHandle.WaitOne(5);
            }
        }
        catch (Exception e) { Log.Warn($"Audio: {e.Message}"); }
        finally
        {
            foreach (var capture in captures.Values) capture.Dispose();
            player?.Dispose();
            if (remote) bridge!.Send(() => bridge.Link.Send(BridgeMessage.AudioStop, []));
        }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        if (_thread.Join(6000)) _cancel.Dispose();
    }
}
