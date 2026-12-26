using BeastSpace.Rendering;
using System.Runtime.InteropServices;
using Xunit;

public class OutputCursorTests
{
    [DllImport("user32")] private static extern nint SendMessageW(nint window, uint message, nint w, nint l);
    [DllImport("user32")] private static extern nint GetCursor();
    [DllImport("user32")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32")] private static extern nint LoadCursorW(nint instance, nint name);

    [Fact]
    public void OnlyGlassesHideLocalPointer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var arrow = LoadCursorW(0, 32512);
        Assert.NotEqual(0, arrow);
        var previous = SetCursor(arrow);
        try
        {
            foreach (bool preview in new[] { false, true })
            {
                using var output = new OutputWindow(preview, -30000, 0, 320, 240);
                SetCursor(preview ? 0 : arrow);
                SendMessageW(output.Handle, 0x20, output.Handle, 1);
                Assert.Equal(preview ? arrow : 0, GetCursor());
            }
        }
        finally { SetCursor(previous); }
    }
}
