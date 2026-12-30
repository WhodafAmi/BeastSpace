using System.Runtime.InteropServices;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace;

/// <summary>Пульт телефона: ввод в Windows и настройки. Телефон — тот компьютер, к которому подключены очки.</summary>
public sealed partial class Session
{
    private readonly RemoteKeys _keys = new();
    private readonly GazeCursor _laser = new();
    private double _zeroYaw, _zeroPitch;
    private long _pointedAt;
    private string _remoteError = "";
    /// <summary>Пульт поменял настройки: окну пора перечитать их. В потоке интерфейса.</summary>
    public event Action? RemoteChanged;

    private void AttachRemote(BridgeClient client)
    {
        client.Input += input => { if (ReferenceEquals(Bridge, client)) OnInput(input); };
        client.Command += command => System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            if (!ReferenceEquals(Bridge, client)) return;
            try { _remoteError = ""; await OnCommandAsync(command); }
            catch (Exception e) when (e is not OutOfMemoryException) { _remoteError = e.Message; Log.Error($"Пульт: {command.Op}", e); }
            RemoteChanged?.Invoke();
            SendRemote();
        });
    }

    private void ReleaseRemote() => _keys.ReleaseAll();

    private void OnInput(RemoteInput i)
    {
        switch (i.Kind)
        {
            case InputKind.PointZero:
                // Луч совмещается с тем, куда сейчас смотрят.
                if (Engine?.Gaze is { } gaze) (_zeroYaw, _zeroPitch) = (gaze.YawDeg - i.A / 100.0, gaze.PitchDeg - i.B / 100.0);
                _laser.Reset();
                break;
            // Нажатие качает телефон: щёлкаем там, куда целились чуть раньше.
            case InputKind.Button when i.B != 0 && _keys.Idle && System.Diagnostics.Stopwatch.GetElapsedTime(_pointedAt).TotalSeconds < 0.5:
                var (px, py) = _laser.Press(Seconds);
                SetCursorPos((int)Math.Round(px), (int)Math.Round(py));
                _keys.Apply(i);
                break;
            case InputKind.Point:
                _pointedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (Engine?.Aim(Math.IEEERemainder(i.A / 100.0 + _zeroYaw, 360), i.B / 100.0 + _zeroPitch) is not { Area: { } d } hit) break;
                var (x, y) = _laser.Update(d.X + hit.Uv.X * (d.Width - 1), d.Y + hit.Uv.Y * (d.Height - 1), Seconds, 0.5);
                SetCursorPos((int)Math.Round(x), (int)Math.Round(y));
                break;
            default: _keys.Apply(i); break;
        }
    }

    private static double Seconds => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    private void SendRemote()
    {
        if (Bridge is not { } link) return;
        var ws = Workspace;
        link.SendRemote(new RemoteState(Config.Bridge.Id, BridgeHost.DisplayName(Config.Bridge), OwnAddresses.All(), Engine?.Target is not null,
            _remoteError.Length > 0 ? _remoteError : Status, (int)ws.Follow, ws.Smoothing, ws.PredictionMs, ws.IpdMm, ws.FovDiagonal, Engine?.Stats?.LinkMs ?? 0,
            Config.Bridge.BitrateMbps, Config.Audio.Mode != AudioMode.Off,
            [.. ws.Screens.Select(s => new RemoteScreen(s.Id, s.Name, s.Source == ScreenSource.Virtual, s.Enabled, s.Width, s.Height, s.ScalePercent, s.Yaw, s.Pitch, s.Distance, s.DiagonalInches, s.Curvature, s.HeadLocked))]));
    }

    private async Task OnCommandAsync(RemoteCommand c)
    {
        var ws = Workspace;
        var screen = ws.Screens.FirstOrDefault(s => s.Id == c.Id);
        double n = double.IsFinite(c.Number) ? c.Number : 0;
        bool modes = false;
        switch (c.Op)
        {
            case "start": if (!Active || Engine is null) await StartAsync(false); return;
            case "stop": await StopAsync(); return;
            case "recenter": Recenter(); return;
            case "restore": RestorePlaces(); break;
            case "follow": ws.Follow = (FollowMode)Math.Clamp((int)n, 0, 2); break;
            case "smoothing": ws.Smoothing = Math.Clamp(n, 0, 100); break;
            case "prediction": ws.PredictionMs = Math.Clamp(n, 0, 60); break;
            case "ipd": ws.IpdMm = Math.Clamp(n, 50, 80); break;
            case "fov": ws.FovDiagonal = Math.Clamp(n, 30, 100); break;
            case "sound":
                Config.Audio.Mode = n != 0 ? AudioMode.All : AudioMode.Off;
                RefreshAudio();
                break;
            case "bitrate":
                int bitrate = (int)Math.Clamp(n, 8, 400);
                if (Bridge is null || Config.Bridge.BitrateMbps == bitrate && Bridge.Bitrate == bitrate) return;
                Config.Bridge.BitrateMbps = Bridge.Bitrate = bitrate;
                // Кодировщик берёт новый поток только при запуске: проверка состояния откроет показ заново.
                await _gate.WaitAsync();
                try { if (Engine is not null) CloseEngine(); }
                finally { _gate.Release(); }
                break;
            case "scale": SpaceLayout.Scale(ws.Screens, Math.Clamp(n, 0.5, 2), ws.Surface); break;
            case "layout" when Layouts.All.Any(l => l.Id == c.Value):
                var built = Layouts.Build(c.Value, 0, ws.Surface, HostScreens(), ws.FovDiagonal);
                ws.Screens.Clear();
                ws.Screens.AddRange(built);
                modes = true;
                break;
            case "add" when ws.VirtualScreens.Count() < VddSettings.MaxMonitors:
                var added = new ScreenConfig { Source = ScreenSource.Virtual, Name = $"Монитор {ws.Screens.Count + 1}" };
                added.SetPixelPerfect(ws.FovDiagonal);
                Layouts.Place(added, ws.Screens, ws.Surface);
                ws.Screens.Add(added);
                modes = true;
                break;
            case "add": throw new InvalidOperationException($"Больше {VddSettings.MaxMonitors} виртуальных мониторов нельзя.");
            case "remove" when screen is not null:
                ws.Screens.Remove(screen);
                modes = screen.Source == ScreenSource.Virtual;
                break;
            case "set" when screen is not null:
                Gaze.LetGo();
                switch (c.Value)
                {
                    case "yaw": screen.Yaw = Math.Round(Math.IEEERemainder(screen.Yaw + n, 360), 2); break;
                    case "pitch": screen.Pitch = Math.Clamp(screen.Pitch + n, -SpaceLayout.MaxPitch(ws.Surface), SpaceLayout.MaxPitch(ws.Surface)); break;
                    case "here" when Engine?.Gaze is { } gaze:
                        (screen.HeadLocked, screen.Yaw, screen.Pitch) = (false, Math.Round(Math.IEEERemainder(gaze.YawDeg, 360), 1), Math.Round(Math.Clamp(gaze.PitchDeg, -SpaceLayout.MaxPitch(ws.Surface), SpaceLayout.MaxPitch(ws.Surface)), 1));
                        break;
                    case "distance": screen.Distance = Math.Clamp(n, 0.3, 20); break;
                    case "diagonal": screen.DiagonalInches = Math.Clamp(n, 10, 400); break;
                    case "curvature": screen.Curvature = Math.Clamp(n, 0, 100); break;
                    case "locked": screen.HeadLocked = n != 0; break;
                    case "enabled": screen.Enabled = n != 0; modes = screen.Source == ScreenSource.Virtual; break;
                    case "scale" when screen.Source == ScreenSource.Virtual: screen.ScalePercent = (int)Math.Clamp(n, 100, 300); modes = true; break;
                    case "size" when screen.Source == ScreenSource.Virtual && (int)n is var height and (1080 or 1440 or 2160 or 1920):
                        (screen.Width, screen.Height) = height == 1920 ? (1080, 1920) : (height * 16 / 9, height);
                        screen.SetPixelPerfect(ws.FovDiagonal);
                        modes = true;
                        break;
                }
                SpaceLayout.Resolve(screen, ws.Screens, ws.Surface);
                break;
            default: return;
        }
        UpdateScene();
        RequestArrange();
        SettingsChanged?.Invoke();
        if (modes) await ApplyMonitorsAsync();
    }
}

/// <summary>Мышь и клавиатура Windows по просьбе телефона. Помнит зажатое, чтобы обрыв связи ничего не оставил нажатым.</summary>
internal sealed class RemoteKeys
{
    private readonly Lock _gate = new();
    private readonly HashSet<int> _buttons = [], _down = [];

    public bool Idle { get { lock (_gate) return _buttons.Count == 0; } }

    public void Apply(RemoteInput i)
    {
        lock (_gate)
            switch (i.Kind)
            {
                case InputKind.Move: Send(Mouse(0x0001, Math.Clamp(i.A, -2000, 2000), Math.Clamp(i.B, -2000, 2000))); break;
                case InputKind.Wheel:
                    if (i.B != 0) Send(Mouse(0x0800, data: Math.Clamp(i.B, -1200, 1200)));
                    if (i.A != 0) Send(Mouse(0x1000, data: Math.Clamp(i.A, -1200, 1200)));
                    break;
                case InputKind.Button when i.A is >= 0 and <= 2:
                    if (i.B != 0 ? _buttons.Add(i.A) : _buttons.Remove(i.A)) Send(Button(i.A, i.B != 0));
                    break;
                case InputKind.Key when i.A is > 0 and < 255:
                    if (i.B != 0) _down.Add(i.A); else if (!_down.Remove(i.A)) break;
                    Send(Key(i.A, i.B != 0));
                    break;
                case InputKind.Text:
                    foreach (char c in i.Text.ReplaceLineEndings("\n"))
                        if (c == '\n') Send(Key(0x0D, true), Key(0x0D, false));
                        else if (!char.IsControl(c)) Send(new INPUT { type = 1, key = new KEYBDINPUT { scan = c, flags = 4 } }, new INPUT { type = 1, key = new KEYBDINPUT { scan = c, flags = 6 } });
                    break;
            }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (int b in _buttons) Send(Button(b, false));
            foreach (int k in _down) Send(Key(k, false));
            _buttons.Clear();
            _down.Clear();
        }
    }

    private static INPUT Mouse(uint flags, int x = 0, int y = 0, int data = 0) => new() { type = 0, mouse = new MOUSEINPUT { x = x, y = y, data = (uint)data, flags = flags } };
    private static INPUT Button(int button, bool down) => Mouse(button switch { 0 => down ? 2u : 4u, 1 => down ? 8u : 16u, _ => down ? 32u : 64u });

    private static INPUT Key(int key, bool down)
    {
        // Играм нужен скан-код, а стрелкам и соседним клавишам — признак расширенной.
        bool extended = key is >= 0x21 and <= 0x2E or 0x5B or 0x5C or 0x6F or 0xA3 or 0xA5 or 0x90;
        return new() { type = 1, key = new KEYBDINPUT { vk = (ushort)key, scan = (ushort)MapVirtualKey((uint)key, 0), flags = (down ? 0u : 2u) | (extended ? 1u : 0u) } };
    }

    private static unsafe void Send(params ReadOnlySpan<INPUT> inputs)
    {
        fixed (INPUT* p = inputs)
            if (SendInput((uint)inputs.Length, p, sizeof(INPUT)) != inputs.Length) Log.Warn($"Пульт: Windows не приняла ввод, код {Marshal.GetLastWin32Error()}.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int x, y; public uint data, flags, time; public nint extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public nint extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mouse; [FieldOffset(8)] public KEYBDINPUT key; }

    [DllImport("user32", SetLastError = true)] private static extern unsafe uint SendInput(uint count, INPUT* inputs, int size);
    [DllImport("user32", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint code, uint type);
}
