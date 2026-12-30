using System.Diagnostics;
using System.Net;
using Android.App;
using Android.Content;
using Android.Hardware.Display;
using Android.Media;
using Android.Views;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;
using Java.Util.Concurrent.Locks;

using Activity = Android.App.Activity;

namespace BeastSpace.Droid;

/// <summary>Телефон как хозяин очков.</summary>
public sealed class AndroidHost(Context app, Func<Activity?> activity, Action<bool> keepAwake) : IHostPlatform
{
    // Входящие в своей сети Android не закрывает.
    public void AllowIncoming() { }
    public (bool Blocked, string Problem) CheckIncoming() => (false, "");
    public string LocalAddress() => Networks().FirstOrDefault()?.Address.ToString() ?? "127.0.0.1";
    public string Explain(IReadOnlyList<string> addresses, Exception e) =>
        $"Компьютер {addresses.FirstOrDefault()} не отвечает. Проверьте, что BeastSpace на нём открыт и обновлён, а телефон с ним в одной сети или VPN включён на обоих.";

    /// <summary>Wi-Fi, провод и собственная точка доступа. Мобильная сеть и VPN не подходят.</summary>
    public static IEnumerable<LocalNetwork> Networks()
    {
        var found = new List<LocalNetwork>();
        try
        {
            for (var all = Java.Net.NetworkInterface.NetworkInterfaces; all is { HasMoreElements: true };)
            {
                var n = (Java.Net.NetworkInterface)all.NextElement()!;
                string name = n.Name ?? "";
                if (!n.IsUp || n.IsLoopback || new[] { "rmnet", "ccmni", "pdp", "tun", "ppp", "v4-", "dummy", "clat" }.Any(name.StartsWith)) continue;
                foreach (var a in n.InterfaceAddresses ?? [])
                {
                    if (a.Address?.GetAddress() is not { Length: 4 } bytes) continue;
                    uint mask = a.NetworkPrefixLength == 0 ? 0 : uint.MaxValue << 32 - a.NetworkPrefixLength;
                    found.Add(new(new IPAddress(bytes), new IPAddress([(byte)(mask >> 24), (byte)(mask >> 16), (byte)(mask >> 8), (byte)mask]), name.StartsWith("eth") ? 0 : 1));
                }
            }
        }
        catch (Java.Net.SocketException e) { Log.Warn($"Сети телефона: {e.Message}"); }
        return found.Where(f => Subnet.IsPrivate(f.Address)).OrderBy(f => f.Rank);
    }

    /// <summary>Внешний дисплей. Очков среди нескольких дисплеев не узнать, но второго у телефона и не бывает.</summary>
    public static Display? GlassesDisplay(Context c) => ((DisplayManager)c.GetSystemService(Context.DisplayService)!).GetDisplays(DisplayManager.DisplayCategoryPresentation)?.FirstOrDefault(d => d.IsValid && d.DisplayId != Display.DefaultDisplay);

    /// <summary>
    /// Включён ли Samsung DeX. Он отдаёт очки своему рабочему столу: окна приложений на них не попадают, хотя система считает их видимыми.
    /// </summary>
    public static bool DexOn(Context c)
    {
        try
        {
            var config = c.Resources!.Configuration!;
            var type = config.Class;
            return type.GetField("semDesktopModeEnabled").GetInt(config) == type.GetField("SEM_DESKTOP_MODE_ENABLED").GetInt(null);
        }
        // Не Samsung: таких полей нет.
        catch (Java.Lang.Exception) { return false; }
    }

    public HostDisplay? FindDisplay()
    {
        if (GlassesDisplay(app) is not { } d) return null;
        var mode = GlassesOutput.BestMode(d);
        return new(mode.PhysicalWidth, mode.PhysicalHeight, (int)Math.Round(mode.RefreshRate), d.DisplayId);
    }

    public bool Atlas => true;
    public bool NativeAnchor => Hub.Current?.Config.GlassesAnchor ?? false;

    public IBridgeViewer OpenViewer(HostDisplay display, BridgeVideo format, PoseTracker tracker, Action<int> shown) =>
        new RemoteViewer(app, activity(), ((DisplayManager)app.GetSystemService(Context.DisplayService)!).GetDisplay((int)display.Native!) ?? throw new InvalidOperationException("Дисплей очков пропал."), format, tracker, shown);

    public IHostAudio? OpenAudio() => new Audio();
    public ITicker CreateTicker(double hz) => new Ticker(hz);
    public void KeepAwake(bool on) => keepAwake(on);

    private sealed class Audio : IHostAudio
    {
        private readonly AudioTrack _track;

        public Audio()
        {
            const int bytes = AudioMix.Chunk * 2;
            _track = new AudioTrack.Builder()
                .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Movie)!.Build()!)
                .SetAudioFormat(new AudioFormat.Builder().SetSampleRate(AudioMix.Rate)!.SetEncoding(Android.Media.Encoding.Pcm16bit)!.SetChannelMask(ChannelOut.Stereo)!.Build()!)
                .SetBufferSizeInBytes(Math.Max(bytes * 6, AudioTrack.GetMinBufferSize(AudioMix.Rate, ChannelOut.Stereo, Android.Media.Encoding.Pcm16bit)))
                .SetPerformanceMode(AudioTrackPerformanceMode.LowLatency).Build()!;
            _track.Play();
        }

        /// <summary>Android сам ведёт звук в очки, если они объявили себя звуковым устройством.</summary>
        public string Name => _track.RoutedDevice?.ProductNameFormatted?.ToString() ?? "звук телефона";
        // Не поместилось — значит, накопилась задержка: лишнее лучше потерять, чем слушать с опозданием.
        public void Play(short[] samples, int count) => _track.Write(samples, 0, count, WriteMode.NonBlocking);
        public void Dispose() { _track.Pause(); _track.Flush(); _track.Release(); }
    }

    private sealed class Ticker(double hz) : ITicker
    {
        private readonly long _step = (long)(Stopwatch.Frequency / hz);
        private long _next = Stopwatch.GetTimestamp();

        public void Wait()
        {
            _next += _step;
            long now = Stopwatch.GetTimestamp();
            if (_next < now - _step * 4) _next = now;
            // parkNanos точнее Thread.Sleep: у того шаг — целая миллисекунда.
            while ((now = Stopwatch.GetTimestamp()) < _next) LockSupport.ParkNanos((_next - now) * 1_000_000_000 / Stopwatch.Frequency);
        }

        public void Dispose() { }
    }
}
