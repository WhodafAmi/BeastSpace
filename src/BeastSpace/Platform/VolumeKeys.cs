using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BeastSpace.Core;

namespace BeastSpace.Platform;

/// <summary>
/// Громкость Beast меняет ещё и как мультимедийная клавиатура: нажатие уходит прямо в Windows. Пока кнопки очков заняты программой,
/// клавиши громкости придерживаются на мгновение: от очков — становятся нажатиями, от настоящей клавиатуры — отдаются Windows обратно.
/// </summary>
internal sealed class VolumeKeys : IDisposable
{
    private const byte Down = 0xAE, Up = 0xAF;
    /// <summary>Наши собственные нажатия для проверки: в остальном нажатия программ не трогаем.</summary>
    internal const nint TestMark = 0xBEA57;
    private readonly Func<long> _glassesAt;
    private readonly Action<bool> _pressed;
    private readonly Action<byte> _replay;
    private readonly HookProc _proc;
    private readonly ConcurrentDictionary<byte, bool> _held = new();
    private readonly ManualResetEventSlim _ready = new();
    private uint _thread;
    private bool _hooked;

    /// <param name="glassesAt">Когда очки последний раз прислали отчёт клавиатуры (Stopwatch).</param>
    /// <param name="pressed">Нажата громкость на очках: true — громче.</param>
    public VolumeKeys(Func<long> glassesAt, Action<bool> pressed, Action<byte>? replay = null)
    {
        (_glassesAt, _pressed, _replay, _proc) = (glassesAt, pressed, replay ?? Replay, OnKey);
        new Thread(Loop) { IsBackground = true, Name = "Клавиши громкости", Priority = ThreadPriority.AboveNormal }.Start();
        _ready.Wait(2000);
    }

    private void Loop()
    {
        _thread = GetCurrentThreadId();
        PeekMessageW(out _, 0, 0, 0, 0);
        nint hook = SetWindowsHookExW(13, _proc, GetModuleHandleW(null), 0);
        _hooked = hook != 0;
        if (!_hooked) Log.Warn($"Клавиши громкости не перехвачены: код {Marshal.GetLastWin32Error()}.");
        _ready.Set();
        while (_hooked && GetMessageW(out _, 0, 0, 0) > 0) { }
        if (_hooked) UnhookWindowsHookEx(hook);
    }

    private nint OnKey(int code, nint message, ref KBDLLHOOKSTRUCT k)
    {
        byte key = (byte)k.vkCode;
        // Вставленные программами нажатия, в том числе возвращённые нами, проходят мимо.
        if (code < 0 || key is not (Down or Up) || (k.flags & 0x10) != 0 && k.extra != TestMark) return CallNextHookEx(0, code, message, ref k);
        if ((k.flags & 0x80) != 0) _held.TryRemove(key, out _);
        else _ = JudgeAsync(key, Stopwatch.GetTimestamp());
        return 1;
    }

    private async Task JudgeAsync(byte key, long at)
    {
        // Кнопку держат: первое нажатие уже засчитано.
        if (_held.ContainsKey(key)) return;
        // Отчёт очков и клавиша приходят почти вместе, но в любом порядке.
        await Task.Delay(60);
        if (Math.Abs(Stopwatch.GetElapsedTime(_glassesAt(), at).TotalMilliseconds) > 120) { _replay(key); return; }
        _held[key] = true;
        _pressed(key == Up);
        await Task.Delay(1500);
        // Отпускание могло потеряться.
        _held.TryRemove(key, out _);
    }

    private static void Replay(byte key) => Press(key, 0);

    internal static unsafe void Press(byte key, nint mark)
    {
        var input = stackalloc INPUT[2];
        input[0] = new() { type = 1, vk = key, extra = mark };
        input[1] = new() { type = 1, vk = key, flags = 2, extra = mark };
        SendInput(2, input, sizeof(INPUT));
    }

    public void Dispose() { if (_hooked) PostThreadMessageW(_thread, 0x0012, 0, 0); }

    private delegate nint HookProc(int code, nint message, ref KBDLLHOOKSTRUCT key);
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint extra; }
    private struct MSG { public nint hwnd; public uint message; public nint w, l; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public ushort vk; [FieldOffset(12)] public uint flags; [FieldOffset(24)] public nint extra; }
    [DllImport("user32", SetLastError = true)] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int code, nint message, ref KBDLLHOOKSTRUCT key);
    [DllImport("user32")] private static extern int GetMessageW(out MSG m, nint hwnd, uint min, uint max);
    [DllImport("user32")] private static extern bool PeekMessageW(out MSG m, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [DllImport("user32", SetLastError = true)] private static extern unsafe uint SendInput(uint count, INPUT* inputs, int size);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
