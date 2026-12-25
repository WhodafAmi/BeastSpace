using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BeastSpace.Platform;

/// <summary>Ровный такт с точностью около 0,5 мс. Обычный Sleep в Windows ошибается до 15 мс.</summary>
public sealed class PreciseTimer : Bridge.ITicker
{
    private readonly nint _handle;
    private readonly long _period;
    private long _next;

    public PreciseTimer(double hz)
    {
        _handle = CreateWaitableTimerExW(0, null, 2, 0x1F0003);
        if (_handle == 0) _handle = CreateWaitableTimerExW(0, null, 0, 0x1F0003);
        _period = (long)(Stopwatch.Frequency / hz);
        _next = Stopwatch.GetTimestamp();
    }

    public void Wait()
    {
        long now = Stopwatch.GetTimestamp();
        _next += _period;
        // Отстали больше чем на такт: пропущенное не навёрстываем.
        if (_next < now - _period) _next = now;
        long due = -(_next - now) * 10_000_000 / Stopwatch.Frequency;
        if (due >= 0) return;
        if (SetWaitableTimer(_handle, in due, 0, 0, 0, false)) WaitForSingleObject(_handle, 1000);
        else Thread.Sleep(1);
    }

    public void Dispose() => CloseHandle(_handle);

    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint CreateWaitableTimerExW(nint security, string? name, uint flags, uint access);
    [DllImport("kernel32")] private static extern bool SetWaitableTimer(nint timer, in long due, int period, nint routine, nint arg, bool resume);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
