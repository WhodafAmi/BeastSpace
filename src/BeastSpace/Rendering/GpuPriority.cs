using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BeastSpace.Rendering;

/// <summary>
/// Игра занимает видеокарту целиком, и кадры для очков начинают опаздывать: экраны дёргаются.
/// Поднимаем очередь своего процесса и устройства, как это делают программы записи экрана.
/// </summary>
internal static class GpuPriority
{
    private const int High = 4;

    public static void Raise(ID3D11Device device)
    {
        // Без прав администратора Windows откажет: тогда остаётся обычная очередь.
        int status = D3DKMTSetProcessSchedulingPriorityClass(GetCurrentProcess(), High);
        try
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            dxgi.GPUThreadPriority = 7;
        }
        catch (SharpGen.Runtime.SharpGenException) { }
        if (status != 0) Platform.Log.Info($"Повышенная очередь видеокарты не выдана (0x{status:X8}).");
    }

    [DllImport("gdi32")] private static extern int D3DKMTSetProcessSchedulingPriorityClass(nint process, int priority);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
}
