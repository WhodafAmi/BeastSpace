using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vector4 = System.Numerics.Vector4;

namespace BeastSpace.Rendering;

/// <summary>Форма курсора из Desktop Duplication: обычный слой и слой инверсии (текстовый курсор и т. п.).</summary>
public sealed class CursorShape(ID3D11Device device) : IDisposable
{
    public ID3D11ShaderResourceView? Color { get; private set; }
    public ID3D11ShaderResourceView? Invert { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <param name="type">1 — монохромный, 2 — цветной с альфой, 4 — цветной с маской.</param>
    public void Load(byte[] data, int type, int width, int height, int pitch)
    {
        Dispose();
        if (type == 1) height /= 2;
        Width = width;
        Height = height;
        var color = new uint[width * height];
        var invert = new uint[width * height];
        bool anyInvert = false;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * width + x;
            if (type == 1)
            {
                int mask = 0x80 >> (x & 7);
                bool and = (data[y * pitch + x / 8] & mask) != 0;
                bool xor = (data[(y + height) * pitch + x / 8] & mask) != 0;
                if (!and) color[i] = xor ? 0xFFFFFFFF : 0xFF000000;
                else if (xor) { invert[i] = 0xFFFFFFFF; anyInvert = true; }
            }
            else
            {
                uint p = MemoryMarshal.Read<uint>(data.AsSpan(y * pitch + x * 4));
                uint a = p >> 24;
                if (type == 4)
                {
                    if (a == 0) color[i] = p | 0xFF000000;
                    else if ((p & 0xFFFFFF) != 0) { invert[i] = p | 0xFF000000; anyInvert = true; }
                }
                else color[i] = a << 24 | (p >> 16 & 255) * a / 255 << 16 | (p >> 8 & 255) * a / 255 << 8 | (p & 255) * a / 255;
            }
        }
        Color = Upload(color);
        if (anyInvert) Invert = Upload(invert);
    }

    private unsafe ID3D11ShaderResourceView Upload(uint[] pixels)
    {
        fixed (uint* p = pixels)
        {
            using var texture = device.CreateTexture2D(
                new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)Width, (uint)Height, 1, 1, BindFlags.ShaderResource),
                [new SubresourceData((nint)p, (uint)Width * 4)]);
            return device.CreateShaderResourceView(texture);
        }
    }

    public void Dispose()
    {
        Color?.Dispose();
        Invert?.Dispose();
        Color = Invert = null;
    }
}

/// <summary>Рисует курсор прямо в текстуру экрана, поэтому он корректно ложится на изогнутую панель.</summary>
public sealed class CursorPainter : IDisposable
{
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _constants;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11BlendState _alpha, _invert;

    public CursorPainter(ID3D11Device device)
    {
        _vs = device.CreateVertexShader(ShaderSource.Compile("cursor", "VsMain", "vs_5_0"));
        _ps = device.CreatePixelShader(ShaderSource.Compile("cursor", "PsMain", "ps_5_0"));
        _constants = device.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Default));
        _sampler = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipPoint, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
        _alpha = device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
        // Инверсия: c' = s·(1 − c) + c·(1 − s).
        _invert = device.CreateBlendState(new BlendDescription(Blend.InverseDestinationColor, Blend.InverseSourceColor, Blend.Zero, Blend.One));
    }

    public void Draw(ID3D11DeviceContext context, ID3D11RenderTargetView target, int width, int height, CursorShape shape, int x, int y)
    {
        if (shape.Color is null) return;
        var rect = new Vector4(x * 2f / width - 1, 1 - y * 2f / height, (x + shape.Width) * 2f / width - 1, 1 - (y + shape.Height) * 2f / height);
        context.UpdateSubresource(rect, _constants);
        context.OMSetRenderTargets(target);
        context.RSSetViewport(new Viewport(0, 0, width, height));
        context.RSSetState(null);
        context.IASetInputLayout(null);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        context.VSSetShader(_vs);
        context.VSSetConstantBuffer(0, _constants);
        context.PSSetShader(_ps);
        context.PSSetSampler(0, _sampler);
        context.PSSetShaderResource(0, shape.Color);
        context.OMSetBlendState(_alpha);
        context.Draw(4, 0);
        if (shape.Invert is not null)
        {
            context.PSSetShaderResource(0, shape.Invert);
            context.OMSetBlendState(_invert);
            context.Draw(4, 0);
        }
        context.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
    }

    public void Dispose()
    {
        _vs.Dispose(); _ps.Dispose(); _constants.Dispose(); _sampler.Dispose(); _alpha.Dispose(); _invert.Dispose();
    }
}

public static class ShaderSource
{
    public static byte[] Compile(string file, string entry, string profile)
    {
        using var stream = typeof(ShaderSource).Assembly.GetManifestResourceStream($"shaders/{file}.hlsl")
            ?? throw new InvalidOperationException($"Нет шейдера {file}.");
        using var reader = new StreamReader(stream);
        return Vortice.D3DCompiler.Compiler.Compile(reader.ReadToEnd(), entry, file, profile).ToArray();
    }
}
