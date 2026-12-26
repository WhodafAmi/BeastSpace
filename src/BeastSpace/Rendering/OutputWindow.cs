using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BeastSpace.Rendering;

/// <summary>Окно вывода в потоке рендера: на весь экран очков или обычное окно предпросмотра с мышиным обзором.</summary>
public sealed unsafe class OutputWindow : IDisposable
{
    private const string ClassName = "BeastSpaceOutput";
    private static readonly WndProc Proc = HandleMessage;
    private static readonly Lazy<ushort> ClassAtom = new(Register);
    [ThreadStatic] private static OutputWindow? _current;
    private int _dragX, _dragY;
    private bool _dragging;
    private readonly bool _preview;

    public nint Handle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool CloseRequested { get; private set; }
    public bool Visible { get; private set; } = true;
    public float DragYaw { get; private set; }
    public float DragPitch { get; private set; }
    public float PreviewZoom { get; private set; } = 1;

    public OutputWindow(bool preview, int x, int y, int width, int height)
    {
        _preview = preview;
        _ = ClassAtom.Value;
        _current = this;
        uint style = preview ? WS_OVERLAPPEDWINDOW : WS_POPUP;
        uint ex = preview ? 0 : WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        Handle = CreateWindowExW(ex, ClassName, preview ? "BeastSpace — предпросмотр (мышь — обзор, колесо — масштаб)" : "BeastSpace", style,
            x, y, width, height, 0, 0, GetModuleHandleW(null), 0);
        if (Handle == 0) throw new Win32Exception();
        // Окно не должно попадать в собственный захват, иначе появится бесконечный коридор.
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
        ShowWindow(Handle, preview ? 1 : SW_SHOWNOACTIVATE);
        UpdateSize();
        HideOutputCursor();
    }

    public void SetVisible(bool visible)
    {
        if (Visible == visible) return;
        Visible = visible;
        ShowWindow(Handle, visible ? SW_SHOWNOACTIVATE : 0);
        if (visible) HideOutputCursor();
    }

    private void HideOutputCursor()
    {
        if (!_preview && GetCursorPos(out var point) && WindowFromPoint(point) == Handle)
            SetCursor(0);
    }

    public void MoveTo(int x, int y) => SetWindowPos(Handle, 0, x, y, 0, 0, 0x0415);

    public void Pump()
    {
        MSG m;
        while (PeekMessageW(&m, 0, 0, 0, 1)) { TranslateMessage(&m); DispatchMessageW(&m); }
    }

    public void ResetDrag() => DragYaw = DragPitch = 0;

    private void UpdateSize()
    {
        RECT r;
        GetClientRect(Handle, &r);
        Width = r.Right;
        Height = r.Bottom;
    }

    private static nint HandleMessage(nint hwnd, uint msg, nint w, nint l)
    {
        var self = _current;
        if (self is not null && (self.Handle == hwnd || self.Handle == 0))
        {
            int x = (short)(l & 0xFFFF), y = (short)(l >> 16 & 0xFFFF);
            switch (msg)
            {
                // WM_SETCURSOR / HTCLIENT: локальная мышь ноутбука поверх видеопотока.
                case 0x0020 when !self._preview && x == 1:
                    SetCursor(0);
                    return 1;
                case 0x0010: self.CloseRequested = true; return 0;
                case 0x0005: if (self.Handle != 0) self.UpdateSize(); return 0;
                case 0x0014: return 1;
                case 0x0201: self._dragging = true; self._dragX = x; self._dragY = y; SetCapture(hwnd); return 0;
                case 0x0202: self._dragging = false; ReleaseCapture(); return 0;
                case 0x0215: self._dragging = false; return 0;
                case 0x0200 when self._dragging:
                    self.DragYaw += (x - self._dragX) * 0.0022f;
                    self.DragPitch = Math.Clamp(self.DragPitch + (y - self._dragY) * 0.0022f, -1.5f, 1.5f);
                    self._dragX = x;
                    self._dragY = y;
                    return 0;
                case 0x020A: self.PreviewZoom = Math.Clamp(self.PreviewZoom * ((short)(w >> 16 & 0xFFFF) > 0 ? 1.1f : 1 / 1.1f), 0.25f, 6f); return 0;
            }
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    public void Dispose()
    {
        if (Handle != 0) DestroyWindow(Handle);
        Handle = 0;
        if (_current == this) _current = null;
    }

    private static ushort Register()
    {
        fixed (char* name = ClassName)
        {
            var c = new WNDCLASSEX
            {
                cbSize = (uint)sizeof(WNDCLASSEX), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                hInstance = GetModuleHandleW(null), hCursor = LoadCursorW(0, 32512), lpszClassName = name,
            };
            ushort atom = RegisterClassExW(&c);
            return atom != 0 ? atom : throw new Win32Exception();
        }
    }

    private const uint WS_OVERLAPPEDWINDOW = 0xCF0000, WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const int SW_SHOWNOACTIVATE = 4;

    private delegate nint WndProc(nint hwnd, uint msg, nint w, nint l);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint w, l; public uint time; public int x, y; public uint extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style; public nint lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground; public char* lpszMenuName, lpszClassName; public nint hIconSm;
    }
    [DllImport("user32", SetLastError = true)] private static extern ushort RegisterClassExW(WNDCLASSEX* c);
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, RECT* r);
    [DllImport("user32")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32")] private static extern bool PeekMessageW(MSG* m, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern bool TranslateMessage(MSG* m);
    [DllImport("user32")] private static extern nint DispatchMessageW(MSG* m);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32")] private static extern nint WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32")] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
