using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using BeastSpace.Core;

namespace BeastSpace.UI;

/// <summary>Глобальные горячие клавиши: работают поверх любых программ.</summary>
public sealed class Hotkeys : IDisposable
{
    private readonly HwndSource _source;
    private readonly Action<HotkeyAction> _handler;
    private readonly List<int> _ids = [];

    public Hotkeys(nint window, Action<HotkeyAction> handler)
    {
        _source = HwndSource.FromHwnd(window)!;
        _handler = handler;
        _source.AddHook(Hook);
    }

    /// <summary>Возвращает действия, чьи сочетания заняты другой программой или записаны неверно.</summary>
    public List<HotkeyAction> Register(IEnumerable<HotkeyConfig> hotkeys)
    {
        Clear();
        var failed = new List<HotkeyAction>();
        foreach (var h in hotkeys)
        {
            if (h.Keys.Length == 0) continue;
            int id = 0x4200 + (int)h.Action;
            if (TryParse(h.Keys, out var modifiers, out var key) && RegisterHotKey(_source.Handle, id, (uint)modifiers | 0x4000, (uint)KeyInterop.VirtualKeyFromKey(key))) _ids.Add(id);
            else failed.Add(h.Action);
        }
        return failed;
    }

    public void Clear()
    {
        foreach (int id in _ids) UnregisterHotKey(_source.Handle, id);
        _ids.Clear();
    }

    public static string Format(ModifierKeys modifiers, Key key)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        // Цифры верхнего ряда в WPF называются D0…D9.
        parts.Add(key is >= Key.D0 and <= Key.D9 ? ((int)key - (int)Key.D0).ToString() : key.ToString());
        return string.Join('+', parts);
    }

    public static bool TryParse(string text, out ModifierKeys modifiers, out Key key)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;
        foreach (string part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part)
            {
                case "Ctrl": modifiers |= ModifierKeys.Control; break;
                case "Alt": modifiers |= ModifierKeys.Alt; break;
                case "Shift": modifiers |= ModifierKeys.Shift; break;
                case "Win": modifiers |= ModifierKeys.Windows; break;
                case [>= '0' and <= '9']: key = Key.D0 + (part[0] - '0'); break;
                default: if (!Enum.TryParse(part, true, out key)) return false; break;
            }
        }
        return key != Key.None;
    }

    private nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg != 0x0312) return 0;
        handled = true;
        _handler((HotkeyAction)((int)w - 0x4200));
        return 0;
    }

    public void Dispose() { Clear(); _source.RemoveHook(Hook); }

    [DllImport("user32")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
