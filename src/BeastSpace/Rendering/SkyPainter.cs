using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BeastSpace.Core;
using BeastSpace.Platform;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BeastSpace.Rendering;

/// <summary>Фон вокруг экранов и калибровочный узор. Живёт в потоке рендера.</summary>
public sealed class SkyPainter : IDisposable
{
    /// <summary>Больше видеокарта может не принять, а в очках разницы уже нет.</summary>
    private const int MaxPhoto = 8192;
    private readonly ID3D11Device _device;
    private readonly ID3D11VertexShader _skyVs, _barVs;
    private readonly ID3D11PixelShader _skyPs, _barPs;
    private readonly ID3D11Buffer _skyData, _barData;
    private readonly ID3D11SamplerState _around;
    private readonly ID3D11RasterizerState _raster;
    private string _path = "";
    private volatile FrameImage? _loaded;
    private ID3D11Texture2D? _photo;
    private ID3D11ShaderResourceView? _photoView;
    private int _photoWidth;

    /// <summary>Растёт, когда картинка фона догрузилась и кадр пора перерисовать.</summary>
    public int Version { get; private set; }

    public SkyPainter(ID3D11Device device)
    {
        _device = device;
        _skyVs = device.CreateVertexShader(ShaderSource.Compile("sky", "VsMain", "vs_5_0"));
        _skyPs = device.CreatePixelShader(ShaderSource.Compile("sky", "PsMain", "ps_5_0"));
        _barVs = device.CreateVertexShader(ShaderSource.Compile("pattern", "VsMain", "vs_5_0"));
        _barPs = device.CreatePixelShader(ShaderSource.Compile("pattern", "PsMain", "ps_5_0"));
        _skyData = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<SkyConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        _barData = device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<BarConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
        _around = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Wrap, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        _raster = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
    }

    /// <summary>Готовит картинку фона; читается она в стороне, чтобы кадры не ждали диск.</summary>
    public void Prepare(ID3D11DeviceContext context, Workspace ws)
    {
        string path = ws.Background == SpaceBackground.Photo ? ws.BackgroundImage : "";
        if (path != _path)
        {
            _path = path;
            _loaded = null;
            DropPhoto();
            Version++;
            if (path.Length > 0) Task.Run(() => { if (Load(path) is { } image && _path == path) _loaded = image; });
        }
        if (_loaded is not { } ready) return;
        _loaded = null;
        _photo = _device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)ready.Width, (uint)ready.Height, 1, 0, BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags: ResourceOptionFlags.GenerateMips));
        unsafe { fixed (byte* p = ready.Pixels) context.UpdateSubresource(_photo, 0, null, (nint)p, (uint)ready.Width * 4, 0); }
        _photoView = _device.CreateShaderResourceView(_photo);
        context.GenerateMips(_photoView);
        _photoWidth = ready.Width;
        Version++;
    }

    private static FrameImage? Load(string path)
    {
        try
        {
            var size = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path);
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (size.PixelWidth > MaxPhoto) image.DecodePixelWidth = MaxPhoto;
            image.EndInit();
            var pixels = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var bytes = new byte[pixels.PixelWidth * pixels.PixelHeight * 4];
            pixels.CopyPixels(bytes, pixels.PixelWidth * 4, 0);
            Log.Info($"Фон: картинка {pixels.PixelWidth}×{pixels.PixelHeight}.");
            return new FrameImage(pixels.PixelWidth, pixels.PixelHeight, bytes);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or UriFormatException or ArgumentException or COMException or OverflowException or OutOfMemoryException)
        {
            Log.Warn($"Фон: картинка не открылась ({e.Message}).");
            return null;
        }
    }

    /// <summary>Рисует фон в текущую область вывода. Тангенсы — вместе с запасом кадра по краям.</summary>
    public void DrawSky(ID3D11DeviceContext context, ID3D11RenderTargetView target, Workspace ws, Quaternion head, float tanX, float tanY, float offsetX, float offsetY, float width)
    {
        if (ws.Background == SpaceBackground.None || ws.Background == SpaceBackground.Photo && _photoView is null) return;
        float pixel = 2 * tanX / width;
        float lod = MathF.Max(0, MathF.Log2(MathF.Max(1e-3f, _photoWidth * pixel / (2 * MathF.PI))));
        Setup(context, target, _skyVs, _skyPs, _skyData);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.PSSetSampler(0, _around);
        context.UpdateSubresource(new SkyConstants { Head = Matrix4x4.CreateFromQuaternion(head), View = new(tanX, tanY, offsetX, offsetY), Look = new((float)ws.Background, (float)ws.BackgroundBrightness / 100, lod, pixel) }, _skyData);
        if (ws.Background == SpaceBackground.Photo) context.PSSetShaderResource(0, _photoView!);
        context.Draw(3, 0);
    }

    /// <param name="transform">Из долей картинки в кадр либо, для линии в комнате, из тангенсов угла в кадр.</param>
    public void DrawPattern(ID3D11DeviceContext context, ID3D11RenderTargetView target, IReadOnlyList<PatternBar> bars, int eye, in Matrix4x4 transform)
    {
        Setup(context, target, _barVs, _barPs, _barData);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        foreach (var b in bars)
        {
            if (b.Eye >= 0 && b.Eye != eye) continue;
            context.UpdateSubresource(new BarConstants { Transform = transform, Bar = new(b.X, b.Y, b.HalfWidth, b.HalfHeight), Color = new((b.Rgb >> 16 & 255) / 255f, (b.Rgb >> 8 & 255) / 255f, (b.Rgb & 255) / 255f, 1) }, _barData);
            context.Draw(4, 0);
        }
    }

    private void Setup(ID3D11DeviceContext context, ID3D11RenderTargetView target, ID3D11VertexShader vs, ID3D11PixelShader ps, ID3D11Buffer data)
    {
        context.OMSetRenderTargets(target);
        context.OMSetBlendState(null);
        context.RSSetState(_raster);
        context.IASetInputLayout(null);
        context.VSSetShader(vs);
        context.PSSetShader(ps);
        context.VSSetConstantBuffer(0, data);
        context.PSSetConstantBuffer(0, data);
    }

    private void DropPhoto() { _photoView?.Dispose(); _photo?.Dispose(); (_photoView, _photo) = (null, null); }

    public void Dispose()
    {
        _path = "";
        DropPhoto();
        _skyVs.Dispose(); _skyPs.Dispose(); _barVs.Dispose(); _barPs.Dispose(); _skyData.Dispose(); _barData.Dispose(); _around.Dispose(); _raster.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyConstants { public Matrix4x4 Head; public Vector4 View, Look; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BarConstants { public Matrix4x4 Transform; public Vector4 Bar, Color; }
}
