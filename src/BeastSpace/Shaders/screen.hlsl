cbuffer Screen : register(b0)
{
    row_major float4x4 Transform;
    float4 Tone;   // яркость, контраст, насыщенность, гамма
    float4 Look;   // теплота, резкость, непрозрачность, затемнение
    float4 Size;   // ширина, высота текстуры, толщина рамки, 1 — экран уменьшен и нужны mip-уровни
    float4 Frame;  // цвет рамки
};
Texture2D Source : register(t0);
SamplerState Aniso : register(s0);
SamplerState Smooth : register(s1);

struct VsOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };

VsOut VsMain(float3 position : POSITION, float2 uv : TEXCOORD0)
{
    VsOut o;
    o.Position = mul(float4(position, 1), Transform);
    o.Uv = uv;
    return o;
}

float3 Tap(float2 uv) { return Source.SampleLevel(Smooth, uv, 0).rgb; }

// Бикубическая выборка Catmull-Rom за пять обращений: в отличие от линейной не размывает текст между пикселями.
float3 Crisp(float2 uv, float2 grad)
{
    float2 texel = 1 / Size.xy, pos = uv * Size.xy, c = floor(pos - 0.5) + 0.5, f = pos - c;
    float2 w0 = f * (-0.5 + f * (1 - 0.5 * f)), w1 = 1 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2, near = (c - 1) * texel, mid = (c + w2 / w12) * texel, far = (c + 2) * texel;
    float3 m = Tap(mid), l = Tap(float2(near.x, mid.y)), r = Tap(float2(far.x, mid.y)), t = Tap(float2(mid.x, near.y)), b = Tap(float2(mid.x, far.y));
    float wm = w12.x * w12.y, wl = w0.x * w12.y, wr = w3.x * w12.y, wt = w12.x * w0.y, wb = w12.x * w3.y;
    float3 sharp = (m * wm + l * wl + r * wr + t * wt + b * wb) / (wm + wl + wr + wt + wb);
    // Экран чуть мельче пикселей очков: усредняем внутри пикселя, иначе буквы мерцают при движении головы.
    float shrink = saturate((max(grad.x * Size.x, grad.y * Size.y) - 1.03) * 5);
    [branch] if (shrink > 0)
    {
        float3 box = Tap(uv + grad * float2(-0.125, -0.375)) + Tap(uv + grad * float2(0.375, -0.125)) + Tap(uv + grad * float2(0.125, 0.375)) + Tap(uv + grad * float2(-0.375, 0.125));
        sharp = lerp(sharp, box * 0.25, shrink);
    }
    return sharp + (sharp - (l + r + t + b) * 0.25) * Look.y;
}

float4 PsMain(VsOut i) : SV_Target
{
    float2 dx = ddx(i.Uv), dy = ddy(i.Uv), grad = max(abs(dx) + abs(dy), 1e-6);
    float3 c;
    [branch] if (Size.w > 0)
    {
        c = Source.SampleGrad(Aniso, i.Uv, dx, dy).rgb;
        float2 px = max(grad, 1 / Size.xy);
        float3 blur = Source.SampleGrad(Aniso, i.Uv + float2(px.x, 0), dx, dy).rgb + Source.SampleGrad(Aniso, i.Uv - float2(px.x, 0), dx, dy).rgb
                    + Source.SampleGrad(Aniso, i.Uv + float2(0, px.y), dx, dy).rgb + Source.SampleGrad(Aniso, i.Uv - float2(0, px.y), dx, dy).rgb;
        c += (c - blur * 0.25) * Look.y;
    }
    else c = Crisp(i.Uv, grad);
    c = pow(saturate(c), 1 / Tone.w);
    c = saturate((c - 0.5) * Tone.y + 0.5) * Tone.x;
    c = lerp(dot(c, float3(0.2126, 0.7152, 0.0722)).xxx, c, Tone.z);
    c *= float3(1, 1 - 0.18 * Look.x, 1 - 0.55 * Look.x) * (1 - Look.w);
    float2 edge = min(i.Uv, 1 - i.Uv) / grad;
    float d = min(edge.x, edge.y);
    if (Size.z > 0 && d < Size.z) c = Frame.rgb;
    float a = saturate(d) * Look.z;
    return float4(saturate(c) * a, a);
}
